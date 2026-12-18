using Aronia.Cli.Commands;
using Aronia.Cli.Config;
using Aronia.Cli.Output;

namespace Aronia.Cli.Tests;

/// <summary>The environment <c>aronia dev</c> starts the host in.</summary>
public sealed class DevEnvironmentTests
{
    private static readonly Dictionary<string, string> HostOnly = new()
    {
        ["ASPNETCORE_ENVIRONMENT"] = "Development",
        ["DOTNET_WATCH_RESTART_ON_RUDE_EDIT"] = "true",
        // The refresh script and its WebSocket would be refused by the CSP of the host's own pages (the admin, sign-in).
        ["DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH"] = "1",
        ["ConnectionStrings__aronia"] = "Host=127.0.0.1;Port=55432;Username=postgres;Password=postgres;Database=aronia",
        ["Aronia__Authoring__DevelopmentToken"] = "aru_dev_token",
        ["Aronia__Media__BaseUrl"] = "http://localhost:5180",
    };

    [Fact]
    public void Without_a_front_end_the_host_gets_its_database_token_and_no_browser_refresh()
    {
        var environment = DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", null, "secret");

        Assert.Equal(HostOnly, environment);
    }

    [Fact]
    public void With_sqlite_storage_the_host_gets_no_connection_string()
    {
        var environment = DevCommand.HostEnvironment(null, "aru_dev_token", "http://localhost:5180", null, "secret");

        Assert.Equal(HostOnly.Where(v => v.Key != "ConnectionStrings__aronia"), environment);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(""", "storage": "postgres" """, false)]
    [InlineData(""", "storage": "sqlite" """, true)]
    public void Aronia_json_says_where_the_host_keeps_its_content(string storage, bool sqlite) => Assert.Equal(sqlite, Load(storage).Sqlite);

    [Fact]
    public void A_storage_aronia_dev_doesnt_know_is_refused() =>
        Assert.Contains("neither \"postgres\" nor \"sqlite\"", Assert.Throws<CliProblemException>(() => Load(""", "storage": "mysql" """)).Problem.Message, StringComparison.Ordinal);

    private static ProjectConfig Load(string storage)
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-");
        try
        {
            var file = Path.Combine(folder.FullName, ProjectConfig.FileName);
            File.WriteAllText(file, $$"""{ "dev": { "host": "Site.Cms"{{storage}} } }""");
            return ProjectConfig.Load(file, new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = folder.FullName });
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void With_a_front_end_the_revalidate_webhook_is_wired_too()
    {
        var environment = DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", "http://localhost:5181", "secret");

        var expected = new Dictionary<string, string>(HostOnly)
        {
            ["Aronia__Webhooks__Endpoints__web__Url"] = "http://localhost:5181/__aronia/revalidate",
            ["Aronia__Webhooks__Endpoints__web__Secret"] = "secret",
            ["Aronia__Webhooks__Endpoints__web__Kind"] = "revalidate",
        };
        Assert.Equal(expected, environment);
    }

    [Fact]
    public void With_a_front_end_and_a_model_with_one_site_the_sites_origin_is_the_front_ends_url()
    {
        var environment = DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", "http://localhost:5181", "secret", "main");

        Assert.Equal("http://localhost:5181", environment["Aronia__Sites__main__Origin"]);
        // Previews open at the front end too (its origin: the host adds the standard route).
        Assert.Equal("http://localhost:5181", environment["Aronia__Sites__main__PreviewUrl"]);
        Assert.DoesNotContain("Aronia__Sites__main__Origin", DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", null, "secret", "main").Keys);
        // A host per locale: the front end is the default locale's origin.
        var perLocale = DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", "http://localhost:5181", "secret", "main", "en");
        Assert.Equal("http://localhost:5181", perLocale["Aronia__Sites__main__Locales__en__Origin"]);
        Assert.Equal("http://localhost:5181", perLocale["Aronia__Sites__main__Locales__en__PreviewUrl"]);
        Assert.DoesNotContain("Aronia__Sites__main__Origin", perLocale.Keys);
    }

    [Fact]
    public void The_front_end_gets_its_port_the_hosts_url_the_secret_and_astro_telemetry_off()
    {
        var environment = DevCommand.WebEnvironment(5181, "http://localhost:5180", "secret");

        var expected = new Dictionary<string, string>
        {
            ["PORT"] = "5181",
            ["ARONIA_URL"] = "http://localhost:5180",
            ["ARONIA_REVALIDATE_SECRET"] = "secret",
            ["ASTRO_TELEMETRY_DISABLED"] = "1",
        };
        Assert.Equal(expected, environment);
    }
}
