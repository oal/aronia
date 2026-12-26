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
    public void The_host_gets_this_runs_dev_run_value()
    {
        var environment = DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", null, "secret", devRun: "dev_1234");

        Assert.Equal("dev_1234", environment[DevCommand.DevRunVariable]);
        Assert.Equal(HostOnly, environment.Where(pair => pair.Key != DevCommand.DevRunVariable).ToDictionary());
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

    [Theory]
    [InlineData("""{ "dev": { "host": "Site.Cms" } }""", null, 55432)]
    [InlineData("""{ "dev": { "host": "Site.Cms", "pgPort": 55440 } }""", null, 55440)]
    [InlineData("""{ "dev": { "host": "Site.Cms", "pgPort": 55440 } }""", 55441, 55441)]
    public void Dev_pgPort_is_used_when_pg_port_isnt_given_and_pg_port_wins(string json, int? option, int expected)
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-");
        try
        {
            var file = Path.Combine(folder.FullName, ProjectConfig.FileName);
            File.WriteAllText(file, json);
            var config = ProjectConfig.Load(file, new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = folder.FullName });
            Assert.Equal(expected, DevCommand.ResolvePgPort(option, config));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public void An_invalid_dev_pgPort_is_badConfig(int port)
    {
        var problem = Assert.Throws<CliProblemException>(() => Load($""", "pgPort": {port} """)).Problem;
        Assert.Equal("badConfig", problem.Reason);
        Assert.Contains("dev.pgPort", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void After_the_site_is_renamed_the_host_environment_names_the_new_site_only()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-");
        try
        {
            var config = Config(folder.FullName, "main");
            Assert.Equal(DevCommand.OnlySiteState.SingleSite, DevCommand.ReadOnlySite(Context(folder.FullName), config, out var main));
            Assert.Equal(("main", (string?)null), main);
            var before = Environment(config, main);
            Assert.Equal("http://localhost:5181", before["Aronia__Sites__main__Origin"]);

            WriteManifest(folder.FullName, "shop");
            Assert.Equal(DevCommand.OnlySiteState.SingleSite, DevCommand.ReadOnlySite(Context(folder.FullName), config, out var renamed));
            Assert.Equal(("shop", (string?)null), renamed);
            var after = Environment(config, renamed);
            Assert.Equal("http://localhost:5181", after["Aronia__Sites__shop__Origin"]);
            Assert.DoesNotContain("Aronia__Sites__main__Origin", after.Keys);
            Assert.DoesNotContain("Aronia__Sites__main__PreviewUrl", after.Keys);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void After_a_second_site_is_added_the_host_environment_sets_no_sites_address()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-");
        try
        {
            var config = Config(folder.FullName, "main");
            Assert.Equal(DevCommand.OnlySiteState.SingleSite, DevCommand.ReadOnlySite(Context(folder.FullName), config, out var single));
            Assert.NotNull(single);
            WriteManifest(folder.FullName, "main", "docs");
            Assert.Equal(DevCommand.OnlySiteState.NoSingleSite, DevCommand.ReadOnlySite(Context(folder.FullName), config, out var sites));
            Assert.Null(sites);
            var after = Environment(config, sites);
            Assert.DoesNotContain(after.Keys, k => k.StartsWith("Aronia__Sites__", StringComparison.Ordinal));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_manifest_being_written_is_unreadable_not_a_model_without_one_site()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-");
        try
        {
            var config = Config(folder.FullName, "main");
            var path = config.ManifestPath!;
            // The build writes aronia.schema.json in place: an empty or half-written file must not be read as "no single site".
            File.WriteAllText(path, "");
            Assert.Equal(DevCommand.OnlySiteState.Unreadable, DevCommand.ReadOnlySite(Context(folder.FullName), config, out var empty));
            Assert.Null(empty);
            File.WriteAllText(path, """{ "formatVersion": 1, "hash": "sha256:test", "sites": [{ "id": "sho""");
            Assert.Equal(DevCommand.OnlySiteState.Unreadable, DevCommand.ReadOnlySite(Context(folder.FullName), config, out var partial));
            Assert.Null(partial);
            // A valid manifest with no sites is a different answer.
            File.WriteAllText(path, """{ "formatVersion": 1, "hash": "sha256:test", "sites": [], "types": [] }""");
            Assert.Equal(DevCommand.OnlySiteState.NoSingleSite, DevCommand.ReadOnlySite(Context(folder.FullName), config, out var none));
            Assert.Null(none);
            // Once the write completes, the new site is read.
            WriteManifest(folder.FullName, "shop");
            Assert.Equal(DevCommand.OnlySiteState.SingleSite, DevCommand.ReadOnlySite(Context(folder.FullName), config, out var shop));
            Assert.Equal(("shop", (string?)null), shop);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static ProjectConfig Config(string folder, string site)
    {
        File.WriteAllText(Path.Combine(folder, ProjectConfig.FileName), """{ "model": "Model", "dev": { "host": "Site.Cms", "web": "web" } }""");
        WriteManifest(folder, site);
        return ProjectConfig.Load(Path.Combine(folder, ProjectConfig.FileName), Context(folder));
    }

    private static void WriteManifest(string folder, params string[] sites)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "Model")).FullName;
        var list = string.Join(", ", sites.Select(s => $$"""{ "id": "{{s}}", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" }"""));
        File.WriteAllText(Path.Combine(directory, "aronia.schema.json"), $$"""{ "formatVersion": 1, "hash": "sha256:test", "sites": [{{list}}], "types": [] }""");
    }

    private static CliContext Context(string folder) =>
        new() { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = folder };

    private static Dictionary<string, string> Environment(ProjectConfig config, (string Id, string? Locale)? site) =>
        DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", "http://localhost:5181", "secret", site?.Id, site?.Locale);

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
        // Without a front end (Razor, or --no-web) the host serves and previews the site on its own address.
        var hostOnly = DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", null, "secret", "main");
        Assert.Equal("http://localhost:5180", hostOnly["Aronia__Sites__main__Origin"]);
        Assert.Equal("http://localhost:5180", hostOnly["Aronia__Sites__main__PreviewUrl"]);
        Assert.DoesNotContain(hostOnly.Keys, k => k.StartsWith("Aronia__Webhooks__", StringComparison.Ordinal));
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
