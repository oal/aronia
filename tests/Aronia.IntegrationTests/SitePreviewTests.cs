using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Admin;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Each site's preview address (docs/adr/0029-site-host-names-in-configuration.md): <c>Aronia:Sites:{site}:PreviewUrl</c>
/// (an origin, which gets the standard route, or a URL with <c>{token}</c>), a locale's own on a site with a host per locale,
/// else the site's origin with the standard route; <c>sites.list</c> and <c>preview.createToken</c> give it, the admin frames
/// every site's, and the host warns about any on the admin's own origin. Sites' labels come from the model.
/// </summary>
public sealed class SitePreviewTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Route = "/__aronia/preview?path=/#token={token}";

    /// <summary>main at its origin, docs at a template of its own, and hosts per locale (nb's own preview origin).</summary>
    private static readonly Dictionary<string, string?> ThreeSites = new()
    {
        ["Aronia:Sites:main:Origin"] = "https://www.example.com",
        ["Aronia:Sites:docs:PreviewUrl"] = "https://preview.example.org/docs?token={token}",
        ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://en.example.net",
        ["Aronia:Sites:hosts:Locales:nb:Origin"] = "https://nb.example.net",
        ["Aronia:Sites:hosts:Locales:nb:PreviewUrl"] = "https://Preview.Example.net:8443",
        // A media host elsewhere still doesn't widen the admin's media-src.
        ["Aronia:Media:BaseUrl"] = "https://media.example.com",
    };

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?> configuration, ILoggerProvider? logs = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddSite<HostsSite>().AddAdmin();
            if (logs is not null)
            {
                cms.Services.AddSingleton(logs);
            }
        }, configuration: configuration);

    private static JsonNode Site(JsonObject list, string id) => list["items"]!.AsArray().Single(s => (string?)s!["id"] == id)!;

    [Fact]
    public async Task Sites_list_and_preview_tokens_give_each_sites_preview_address()
    {
        await using var host = await StartAsync(ThreeSites);
        var sites = (await host.Authoring.GetJson("sites")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("https://www.example.com" + Route, (string?)Site(sites, "main")["preview"]);
        Assert.Equal("https://www.example.com" + Route, (string?)Site(sites, "main")["previews"]!["en"]);
        Assert.Equal("https://preview.example.org/docs?token={token}", (string?)Site(sites, "docs")["preview"]);
        Assert.Equal(["en", "nb"], Site(sites, "docs")["previews"]!.AsObject().Select(p => p.Key));
        // A host per locale: each locale's own (an origin given as a preview address is written as an origin is), the default locale's for the site.
        Assert.Equal("https://en.example.net" + Route, (string?)Site(sites, "hosts")["preview"]);
        Assert.Equal("https://preview.example.net:8443" + Route, (string?)Site(sites, "hosts")["previews"]!["nb"]);
        // No label in the test model: the id is the name.
        Assert.Null(Site(sites, "main")["label"]);
        Assert.Empty(Site(sites, "main")["labels"]!.AsObject());

        var main = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal($"https://www.example.com/__aronia/preview?path=/#token={(string)main["secret"]!}", (string?)main["url"]);
        var docs = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "docs", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal($"https://preview.example.org/docs?token={(string)docs["secret"]!}", (string?)docs["url"]);

        // The admin frames every site's preview origin, and nothing else.
        using var http = new HttpClient(host.CreateHandler()) { BaseAddress = host.Authoring.BaseAddress };
        using var page = await http.GetAsync(new Uri(host.Authoring.BaseAddress!, "/admin/"), Ct);
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.EndsWith("; frame-src https://www.example.com https://preview.example.org https://en.example.net https://preview.example.net:8443", csp, StringComparison.Ordinal);
        // Its images come from every site's origins (each locale's, with a host per locale), where the sites' favicons are:
        // origins only, never a path or a wildcard; docs has a preview address but no origin, so nothing of it.
        var images = csp.Split(';', StringSplitOptions.TrimEntries).Single(d => d.StartsWith("img-src ", StringComparison.Ordinal));
        Assert.Equal("img-src 'self' data: https://www.example.com https://en.example.net https://nb.example.net", images);
        Assert.All(images.Split(' ').Skip(3), source => Assert.Matches("^https://[a-z0-9.-]+(:[0-9]+)?$", source));
        // Media comes from the admin's own origin only: never a site's, and never Aronia:Media:BaseUrl.
        var media = csp.Split(';', StringSplitOptions.TrimEntries).Single(d => d.StartsWith("media-src ", StringComparison.Ordinal));
        Assert.Equal("media-src 'self'", media);
        Assert.DoesNotContain("media.example.com", csp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_site_without_an_origin_or_a_preview_address_has_no_preview()
    {
        await using var host = await Hosts.StartAsync();
        var sites = (await host.Authoring.GetJson("sites")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(Site(sites, "main")["preview"]);
        Assert.Empty(Site(sites, "main")["previews"]!.AsObject());
        var created = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        Assert.StartsWith("arp_", (string?)created["secret"], StringComparison.Ordinal);
        Assert.False(created.ContainsKey("url"));
    }

    /// <summary>A blank preview address is unset, as a blank origin is (a deploy's template can leave either empty): the origin's standard route.</summary>
    [Fact]
    public async Task A_blank_preview_address_is_unset()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com",
            ["Aronia:Sites:main:PreviewUrl"] = "  ",
            ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://en.example.net",
            ["Aronia:Sites:hosts:Locales:en:PreviewUrl"] = " ",
        });
        var sites = (await host.Authoring.GetJson("sites")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("https://www.example.com" + Route, (string?)Site(sites, "main")["preview"]);
        Assert.Equal("https://en.example.net" + Route, (string?)Site(sites, "hosts")["previews"]!["en"]);
    }

    [Fact]
    public async Task The_sample_sites_label_and_its_translations_come_from_the_model()
    {
        await using var host = await AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>());
        var site = Site((await host.Authoring.GetJson("sites")).Expect(HttpStatusCode.OK).Json, "main");
        Assert.Equal("Example", (string?)site["label"]);
        Assert.Equal("Eksempel", (string?)site["labels"]!["nb"]);
    }

    [Fact]
    public async Task Preview_addresses_that_arent_one_and_the_removed_keys_fail_at_startup()
    {
        async Task FailsAsync(Dictionary<string, string?> configuration, string message)
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(configuration));
            Assert.Contains(message, Flatten(error), StringComparison.Ordinal);
        }
        // One preview address for every site became one per site.
        await FailsAsync(new() { ["Aronia:Admin:PreviewUrl"] = "https://www.example.com/__aronia/preview?path=/#token={token}" },
            "Aronia:Admin:PreviewUrl was removed: each site has its own preview address. Set Aronia:Sites:{site}:PreviewUrl");
        await FailsAsync(new() { ["Aronia:Mcp:PreviewUrl"] = "https://www.example.com/__aronia/preview?path=/#token={token}", ["Aronia:Sites:main:Origin"] = "https://www.example.com" },
            "Aronia:Mcp:PreviewUrl was removed: each site has its own preview address. Set Aronia:Sites:main:PreviewUrl");
        // A value is an origin or a URL with {token}.
        await FailsAsync(new() { ["Aronia:Sites:main:PreviewUrl"] = "https://www.example.com/preview" }, "Aronia:Sites:main:PreviewUrl is 'https://www.example.com/preview', which is neither an origin");
        await FailsAsync(new() { ["Aronia:Sites:main:PreviewUrl"] = "/__aronia/preview?path=/#token={token}" }, "which is neither an origin");
        await FailsAsync(new() { ["Aronia:Sites:main:PreviewUrl"] = "ftp://www.example.com/#token={token}" }, "which is neither an origin");
        await FailsAsync(new() { ["Aronia:Sites:main:PreviewUrl"] = "https://user@www.example.com/#token={token}" }, "which is neither an origin");
        await FailsAsync(new() { ["Aronia:Sites:hosts:Locales:nb:PreviewUrl"] = "www.example.no" }, "Aronia:Sites:hosts:Locales:nb:PreviewUrl is 'www.example.no'");
        // A locale's own preview address is for a site with a host per locale only, as its other per-locale settings are.
        await FailsAsync(new() { ["Aronia:Sites:docs:Locales:nb:PreviewUrl"] = "https://nb.example.org" }, "Aronia:Sites:docs:Locales is set, but 'docs' doesn't serve each locale on its own host");
        await FailsAsync(new() { ["Aronia:Sites:main:Previewurl2"] = "https://www.example.com" }, "Aronia:Sites:main:Previewurl2 isn't a setting of a site");
    }

    [Fact]
    public async Task The_host_warns_for_each_site_whose_preview_is_on_the_admins_origin()
    {
        var sink = new WarningSink();
        var configuration = new Dictionary<string, string?>(ThreeSites) { ["Aronia:Admin:Origin"] = "https://preview.example.org" };
        await using (await StartAsync(configuration, sink))
        {
            Assert.Contains(sink.Messages, m => m.Contains("The preview of the site 'docs' is on the admin's own origin (https://preview.example.org)", StringComparison.Ordinal));
            Assert.DoesNotContain(sink.Messages, m => m.Contains("site 'main'", StringComparison.Ordinal) || m.Contains("site 'hosts'", StringComparison.Ordinal));
        }

        // A locale's own preview address counts too, and so does one derived from an origin.
        var derived = new WarningSink();
        configuration = new Dictionary<string, string?>(ThreeSites) { ["Aronia:Admin:Origin"] = "https://preview.example.net:8443" };
        await using (await StartAsync(configuration, derived))
        {
            Assert.Contains(derived.Messages, m => m.Contains("site 'hosts'", StringComparison.Ordinal));
        }
        var fromOrigin = new WarningSink();
        configuration = new Dictionary<string, string?>(ThreeSites) { ["Aronia:Admin:Origin"] = "https://www.example.com" };
        await using (await StartAsync(configuration, fromOrigin))
        {
            Assert.Contains(fromOrigin.Messages, m => m.Contains("site 'main'", StringComparison.Ordinal));
        }
    }

    private static string Flatten(Exception error) => error.InnerException is null ? error.Message : error.Message + " " + Flatten(error.InnerException);

    private sealed class WarningSink : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(WarningSink sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    lock (sink.Messages)
                    {
                        sink.Messages.Add(formatter(state, exception));
                    }
                }
            }
        }
    }
}
