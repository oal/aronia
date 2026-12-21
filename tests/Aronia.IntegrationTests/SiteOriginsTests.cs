using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>GET /sites</c> and <c>GET /sites/{site}</c> on the Query API: each served site's locales, URL strategy, origin and
/// whether it may be indexed, from the environment's configuration (docs/adr/0029-site-host-names-in-configuration.md).
/// </summary>
public sealed class SiteOriginsTests
{
    private static void Bearer(HttpRequestMessage request, string token) => request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

    private static readonly Dictionary<string, string?> Production = new()
    {
        ["Aronia:Environment"] = "production", ["Aronia:Authoring:DevelopmentToken"] = null,
    };

    private static async Task<List<string>> OriginWarningsAsync(AroniaTestHost host)
    {
        var logs = new ListLogger<SiteOriginsWarning>();
        var warning = new SiteOriginsWarning(
            host.Services.GetRequiredService<IOptions<AroniaHostOptions>>(),
            host.Services.GetRequiredService<SchemaRegistry>(),
            logs);
        await warning.RunAsync(TestContext.Current.CancellationToken);
        return logs.Warnings;
    }

    [Fact]
    public async Task Outside_development_a_host_with_several_sites_and_no_origins_warns_once_naming_each_key()
    {
        await using var host = await Hosts.StartAsync(Production);
        var warnings = await OriginWarningsAsync(host);
        var warning = Assert.Single(warnings);
        Assert.Contains("Aronia:Sites:main:Origin", warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:Sites:docs:Origin", warning, StringComparison.Ordinal);
        Assert.Contains("several sites", warning, StringComparison.Ordinal);
        Assert.Single(host.Services.GetServices<IAroniaStartupTask>().OfType<SiteOriginsWarning>());
    }

    [Fact]
    public async Task No_origin_warning_in_development_for_one_site_or_with_every_origin_set()
    {
        await using (var development = await Hosts.StartAsync())
        {
            Assert.Empty(await OriginWarningsAsync(development));
        }
        await using (var one = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms => cms.AddSite<MainSite>(), configuration: Production))
        {
            Assert.Empty(await OriginWarningsAsync(one));
        }
        var withOrigins = new Dictionary<string, string?>(Production)
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com",
            ["Aronia:Sites:docs:Origin"] = "https://docs.example.org",
        };
        await using (var all = await Hosts.StartAsync(withOrigins))
        {
            Assert.Empty(await OriginWarningsAsync(all));
        }
    }

    [Fact]
    public async Task The_startup_warning_names_the_missing_origins_once_at_host_start()
    {
        var logs = new CapturingLoggerProvider();
        await using (var host = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        }, configuration: Production))
        {
            var warning = Assert.Single(logs.Entries, e => e.Category.Contains("SiteOriginsWarning", StringComparison.Ordinal));
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Contains("Aronia:Sites:main:Origin", warning.Message, StringComparison.Ordinal);
            Assert.Contains("Aronia:Sites:docs:Origin", warning.Message, StringComparison.Ordinal);
        }
        var clean = new CapturingLoggerProvider();
        await using (await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<ILoggerProvider>(clean);
        }, configuration: new Dictionary<string, string?>(Production)
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com",
            ["Aronia:Sites:docs:Origin"] = "https://docs.example.org",
        }))
        {
            Assert.DoesNotContain(clean.Entries, e => e.Category.Contains("SiteOriginsWarning", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_host_per_locale_site_without_an_origin_is_named_per_locale()
    {
        await using var host = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<HostsSite>(), configuration: Production);
        var warning = Assert.Single(await OriginWarningsAsync(host));
        Assert.Contains("Aronia:Sites:main:Origin", warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:Sites:hosts:Locales:en:Origin", warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:Sites:hosts:Locales:nb:Origin", warning, StringComparison.Ordinal);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task Sites_shows_each_public_sites_origin_per_locale_and_never_its_aliases()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:docs:Origin"] = "https://Docs.Example.org:443/", ["Aronia:Sites:docs:Aliases:0"] = "docs.example.com", ["Aronia:Sites:main:Origin"] = "http://localhost:3000",
            ["Aronia:Sites:main:Indexable"] = "true",
        });
        var reply = (await host.Query.GetJson("sites")).Expect(HttpStatusCode.OK);
        var items = reply.Json["items"]!.AsArray();
        Assert.Equal(["main", "docs"], items.Select(s => (string?)s!["id"]));
        var docs = items[1]!.AsObject();
        Assert.Equal(["en", "nb"], JsonAssert.Strings(docs["locales"]));
        Assert.Equal("en", (string?)docs["defaultLocale"]);
        Assert.Equal("localePrefix", (string?)docs["urlStrategy"]);
        Assert.Equal("https://docs.example.org", (string?)docs["origin"]);
        Assert.Equal("https://docs.example.org", (string?)docs["origins"]!["nb"]);
        Assert.Equal("https://docs.example.org", (string?)docs["origins"]!["en"]);
        // Test hosts run in development: not indexable unless configured so.
        Assert.False((bool)docs["indexable"]!);
        Assert.True((bool)items[0]!["indexable"]!);
        Assert.Equal("http://localhost:3000", (string?)items[0]!["origin"]);
        Assert.DoesNotContain("aliases", docs.Select(p => p.Key));
        Assert.DoesNotContain("docs.example.com", reply.Json.ToJsonString(), StringComparison.Ordinal);
        Assert.NotNull(reply.Header("ETag"));
        Assert.StartsWith("public", reply.Header("Cache-Control"));
        Assert.NotNull(reply.Header("Aronia-Schema"));

        var one = (await host.Query.GetJson("sites/docs")).Expect(HttpStatusCode.OK);
        Assert.Equal("https://docs.example.org", (string?)one.Json["origin"]);
        Assert.Equal(docs["origins"]!.ToJsonString(), one.Json["origins"]!.ToJsonString());
        JsonAssert.Empty(one.Json["meta"]!["cacheTags"]);
        (await host.Query.GetJson("sites/nope")).Problem(HttpStatusCode.NotFound, "not_found", "site");
        (await host.Query.GetJson("sites?site=main")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_site_without_an_origin_has_none_and_indexable_follows_the_environment()
    {
        await using (var host = await Hosts.StartAsync())
        {
            var main = (await host.Query.GetJson("sites/main")).Expect(HttpStatusCode.OK).Json;
            Assert.Null((string?)main["origin"]);
            JsonAssert.Empty(main["origins"]);
            Assert.False((bool)main["indexable"]!);
        }
        await using (var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "production", ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Sites:docs:Indexable"] = "false",
        }))
        {
            var items = (await host.Query.GetJson("sites")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.True((bool)items[0]!["indexable"]!);
            Assert.False((bool)items[1]!["indexable"]!);
        }
    }

    [Fact]
    public async Task A_private_site_is_listed_only_with_a_token_for_it()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Query:PrivateSites:0"] = "main", ["Aronia:Sites:main:Origin"] = "https://intranet.example.com",
        });
        var anonymous = (await host.Query.GetJson("sites")).Expect(HttpStatusCode.OK);
        Assert.Equal(["docs"], anonymous.Json["items"]!.AsArray().Select(s => (string?)s!["id"]));
        Assert.DoesNotContain("intranet", anonymous.Json.ToJsonString(), StringComparison.Ordinal);
        (await host.Query.GetJson("sites/main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");

        var mainToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Main server", ["site"] = "main" }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var docsToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Docs server", ["site"] = "docs" }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;

        var withMain = (await host.Query.GetJson("sites", r => Bearer(r, mainToken))).Expect(HttpStatusCode.OK);
        Assert.Equal(["main", "docs"], withMain.Json["items"]!.AsArray().Select(s => (string?)s!["id"]));
        Assert.True(withMain.Response.Headers.CacheControl!.Private);
        Assert.Equal("https://intranet.example.com", (string?)(await host.Query.GetJson("sites/main", r => Bearer(r, mainToken))).Expect(HttpStatusCode.OK).Json["origin"]);

        var withDocs = (await host.Query.GetJson("sites", r => Bearer(r, docsToken))).Expect(HttpStatusCode.OK);
        Assert.Equal(["docs"], withDocs.Json["items"]!.AsArray().Select(s => (string?)s!["id"]));
        (await host.Query.GetJson("sites/main", r => Bearer(r, docsToken))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await host.Query.GetJson("sites", r => Bearer(r, "arr_nope"))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
    }
}
