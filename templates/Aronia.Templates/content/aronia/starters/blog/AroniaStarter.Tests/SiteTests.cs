//#if (sqlite)
using System.Runtime.CompilerServices;
//#endif
using System.Text.Json.Nodes;
using Aronia;
using Aronia.Jobs;
//#if (razor)
using Aronia.AspNetCore;
using Aronia.Razor;
//#endif
using Aronia.Testing;
//#if (razor)
using AroniaStarter.Cms;
//#endif
using AroniaStarter.Cms.Reactions;
using AroniaStarter.Model;
//#if (razor)
using Microsoft.AspNetCore.Routing;
//#endif
using Microsoft.Extensions.DependencyInjection;

namespace AroniaStarter.Tests;

//#if (sqlite)
internal static class Storage
{
    /// <summary>Every test host gets a SQLite file of its own, as the site has one: no container is needed.</summary>
    [ModuleInitializer]
    internal static void Use() => AroniaSqlite.UseInTests();
}

/// <summary>Integration tests on SQLite, with a database copied per test (docs/spec/11-dx-testing.md#net-aroniatesting).</summary>
//#else
/// <summary>
/// Integration tests on a real Postgres (Testcontainers; rootless Podman works too) with a database cloned per test
/// (docs/spec/11-dx-testing.md#net-aroniatesting).
/// </summary>
//#endif
public sealed class SiteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_post_resolves_on_the_query_api_with_its_category()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>());
        var home = await PublishAsync(host, new FrontPage { Name = "Test blog" }, "home");
        var kitchen = await PublishAsync(host, new Category { Heading = "Kitchen" }, "kitchen", home);
        await PublishAsync(host, new Post { Heading = "A loaf", Summary = "It rises.", PublishedOn = new(2027, 2, 1), Category = kitchen }, "a-loaf");

        var resolved = JsonNode.Parse(await host.Query.GetStringAsync(new Uri("sites/main/resolve?path=/posts/a-loaf", UriKind.Relative), Ct))!;
        Assert.Equal("A loaf", (string?)resolved["entry"]!["fields"]!["heading"]);
        Assert.Equal(kitchen.ToString(), (string?)resolved["entry"]!["fields"]!["category"]!["id"]);
    }

//#if (razor)
    [Fact]
    public async Task A_post_is_on_the_front_page_and_in_its_category_and_tag_only()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>().AddRazorSite<App>());
        var home = await PublishAsync(host, new FrontPage { Name = "Test blog" }, "home");
        var kitchen = await PublishAsync(host, new Category { Heading = "Kitchen" }, "kitchen", home);
        await PublishAsync(host, new Category { Heading = "Garden" }, "garden", home);
        var bread = await PublishAsync(host, new Tag { Label = "Bread" }, "bread");
        await PublishAsync(host, new Tag { Label = "Soup" }, "soup");
        await PublishAsync(host, new Post { Heading = "A loaf", Summary = "It rises.", PublishedOn = new(2027, 2, 1), Category = kitchen, Tags = [bread] }, "a-loaf");

        const string link = "<a href=\"/posts/a-loaf\">A loaf</a>";
        foreach (var path in new[] { "/", "/kitchen", "/tags/bread" })
        {
            Assert.Contains(link, await GetAsync(host, path), StringComparison.Ordinal);
        }
        foreach (var path in new[] { "/garden", "/tags/soup" })
        {
            Assert.DoesNotContain(link, await GetAsync(host, path), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_list_is_in_numbered_pages()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>().AddRazorSite<App>());
        var home = await PublishAsync(host, new FrontPage { Name = "Test blog" }, "home");
        var kitchen = await PublishAsync(host, new Category { Heading = "Kitchen" }, "kitchen", home);
        for (var n = 1; n <= 8; n++)
        {
            await PublishAsync(host, new Post { Heading = $"Post {n}", Summary = "It rises.", PublishedOn = new(2027, 1, n), Category = kitchen }, $"post-{n}");
        }

        var first = await GetAsync(host, "/");
        Assert.Equal(7, Occurrences(first, "<article class=\"post"));
        Assert.Contains("<a href=\"/posts/post-2\">Post 2</a>", first, StringComparison.Ordinal);
        Assert.DoesNotContain("<a href=\"/posts/post-1\">Post 1</a>", first, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Pages\"", first, StringComparison.Ordinal);

        var second = await GetAsync(host, "/?page=2");
        Assert.Equal(1, Occurrences(second, "<article class=\"post"));
        Assert.Contains("<a href=\"/posts/post-1\">Post 1</a>", second, StringComparison.Ordinal);

        // The last ?page= counts, whether it makes the page valid or not.
        var repeated = await GetAsync(host, "/?page=3&page=2");
        Assert.Equal(1, Occurrences(repeated, "<article class=\"post"));
        Assert.Contains("<a href=\"/posts/post-1\">Post 1</a>", repeated, StringComparison.Ordinal);

        foreach (var bad in new[] { "/?page=0", "/?page=-1", "/?page=abc", "/?page=", "/?page=+2", "/?page=2.0", "/?page=02", "/?page=3", "/?page=2&page=3" })
        {
            Assert.Equal(404, await StatusAsync(host, bad));
        }

        // Page 1112 is the last page offset 10 000 reaches (offset 9 997 here, 9 999 without a lead), so its 404 read the
        // list; 1113 is over it and is refused before the list query.
        var within = await AnswerAsync(host, "/?page=1112");
        Assert.Equal(404, within.Status);
        Assert.Contains("l:main:post:en", within.CacheTag, StringComparison.Ordinal);
        Assert.Equal(404, await StatusAsync(host, "/?page=1113"));

        var category = await GetAsync(host, "/kitchen");
        Assert.Equal(8, Occurrences(category, "<article class=\"post"));
        Assert.DoesNotContain("aria-label=\"Pages\"", category, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_post_is_rendered_by_its_template()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>().AddRazorSite<App>());
        var home = await PublishAsync(host, new FrontPage { Name = "Test blog" }, "home");
        var kitchen = await PublishAsync(host, new Category { Heading = "Kitchen" }, "kitchen", home);
        await PublishAsync(host, new Post { Heading = "A loaf", Summary = "It rises.", PublishedOn = new(2027, 2, 1), Category = kitchen }, "a-loaf");

        var page = await GetAsync(host, "/posts/a-loaf");
        Assert.Contains("<h1>A loaf</h1>", page, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/kitchen\">Kitchen</a>", page, StringComparison.Ordinal);
        Assert.Contains("<time datetime=\"2027-02-01\">1 February 2027</time>", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_front_page_the_site_has_no_search_link()
    {
        await using var host = await StartBlogAsync();
        var (status, missing) = await AnswerOnAsync(host, null, "/");
        Assert.Equal(404, status);
        Assert.Contains("<h1>Page not found</h1>", missing, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/search\"", missing, StringComparison.Ordinal);
        Assert.DoesNotContain(">Search<", missing, StringComparison.Ordinal);

        await PublishAsync(host, new FrontPage { Name = "Test blog" }, "home");
        var front = await GetOnAsync(host, null, "/");
        Assert.Contains("href=\"/search\"", front, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_language_search_answers_on_its_own_host_only()
    {
        await using var host = await StartHostsBlogAsync("http://en.example.com", "http://nb.example.com");

        var english = await GetOnAsync(host, "en.example.com", "/search");
        Assert.Contains("<h1>Search</h1>", english, StringComparison.Ordinal);
        var norwegian = await GetOnAsync(host, "nb.example.com", "/search");
        Assert.Contains("<h1>Search</h1>", norwegian, StringComparison.Ordinal);
        var other = await GetOnAsync(host, "other.example.com", "/search");
        Assert.Contains("<h1>Search landing</h1>", other, StringComparison.Ordinal);
        Assert.DoesNotContain("<h1>Search</h1>", other, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_route_on_an_ipv6_host_answers_only_to_that_host_and_port()
    {
        await using var host = await StartHostsBlogAsync("http://[::1]:5180", "http://[::1]:5181");

        var english = await GetOnAsync(host, "[::1]:5180", "/search");
        Assert.Contains("<h1>Search</h1>", english, StringComparison.Ordinal);
        var norwegian = await GetOnAsync(host, "[::1]:5181", "/search");
        Assert.Contains("<h1>Search</h1>", norwegian, StringComparison.Ordinal);
        var other = await GetOnAsync(host, "[::1]:5182", "/search");
        Assert.Contains("<h1>Search landing</h1>", other, StringComparison.Ordinal);
        Assert.DoesNotContain("<h1>Search</h1>", other, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_route_on_an_idn_host_answers_to_its_ascii_and_unicode_names()
    {
        await using var host = await StartHostsBlogAsync("http://münchen.example", "http://nürnberg.example");

        var englishAscii = await GetOnAsync(host, "xn--mnchen-3ya.example", "/search");
        Assert.Contains("<h1>Search</h1>", englishAscii, StringComparison.Ordinal);
        var englishUnicode = await GetOnAsync(host, "münchen.example", "/search");
        Assert.Contains("<h1>Search</h1>", englishUnicode, StringComparison.Ordinal);
        var norwegianAscii = await GetOnAsync(host, "xn--nrnberg-n2a.example", "/search");
        Assert.Contains("<h1>Search</h1>", norwegianAscii, StringComparison.Ordinal);
        var other = await GetOnAsync(host, "xn--kln-sna.example", "/search");
        Assert.Contains("<h1>Search landing</h1>", other, StringComparison.Ordinal);
        Assert.DoesNotContain("<h1>Search</h1>", other, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_route_on_a_punycode_host_answers_to_its_unicode_and_ascii_names()
    {
        await using var host = await StartHostsBlogAsync("http://xn--mnchen-3ya.example", "http://xn--nrnberg-n2a.example");

        var englishAscii = await GetOnAsync(host, "xn--mnchen-3ya.example", "/search");
        Assert.Contains("<h1>Search</h1>", englishAscii, StringComparison.Ordinal);
        var englishUpper = await GetOnAsync(host, "XN--MNCHEN-3YA.EXAMPLE", "/search");
        Assert.Contains("<h1>Search</h1>", englishUpper, StringComparison.Ordinal);
        var englishUnicode = await GetOnAsync(host, "münchen.example", "/search");
        Assert.Contains("<h1>Search</h1>", englishUnicode, StringComparison.Ordinal);
        var norwegianUnicode = await GetOnAsync(host, "nürnberg.example", "/search");
        Assert.Contains("<h1>Search</h1>", norwegianUnicode, StringComparison.Ordinal);
        var other = await GetOnAsync(host, "xn--kln-sna.example", "/search");
        Assert.Contains("<h1>Search landing</h1>", other, StringComparison.Ordinal);
        Assert.DoesNotContain("<h1>Search</h1>", other, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_route_with_a_port_wins_over_the_same_host_without_one()
    {
        await using var host = await StartHostsBlogAsync("http://example.com", "http://example.com:8443");

        var english = await GetOnAsync(host, "example.com", "/search");
        Assert.Contains("<html lang=\"en\">", english, StringComparison.Ordinal);
        Assert.Contains("<h1>Search</h1>", english, StringComparison.Ordinal);
        var englishOnAnotherPort = await GetOnAsync(host, "example.com:9999", "/search");
        Assert.Contains("<html lang=\"en\">", englishOnAnotherPort, StringComparison.Ordinal);
        Assert.Contains("<h1>Search</h1>", englishOnAnotherPort, StringComparison.Ordinal);
        var norwegian = await GetOnAsync(host, "example.com:8443", "/search");
        Assert.Contains("<html lang=\"nb\">", norwegian, StringComparison.Ordinal);
        Assert.Contains("<h1>Search</h1>", norwegian, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_route_with_a_default_port_matches_a_request_without_one()
    {
        await using var host = await StartHostsBlogAsync("http://example.com", "http://example.com:443");

        var english = await GetOnAsync(host, "example.com", "/search", "http");
        Assert.Contains("<html lang=\"en\">", english, StringComparison.Ordinal);
        Assert.Contains("<h1>Search</h1>", english, StringComparison.Ordinal);
        var norwegian = await GetOnAsync(host, "example.com", "/search", "https");
        Assert.Contains("<html lang=\"nb\">", norwegian, StringComparison.Ordinal);
        Assert.Contains("<h1>Search</h1>", norwegian, StringComparison.Ordinal);
        var englishOnExplicitPort = await GetOnAsync(host, "example.com:80", "/search", "https");
        Assert.Contains("<html lang=\"en\">", englishOnExplicitPort, StringComparison.Ordinal);
        Assert.Contains("<h1>Search</h1>", englishOnExplicitPort, StringComparison.Ordinal);
    }

    private static async Task<AroniaTestHost> StartHostsBlogAsync(string englishOrigin, string norwegianOrigin)
    {
        var host = await StartBlogAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Locales:en:Origin"] = englishOrigin,
            ["Aronia:Sites:main:Locales:nb:Origin"] = norwegianOrigin,
        }, hostPerLocale: true);
        var home = await PublishAsync(host, new FrontPage { Name = "Test blog" }, "home");
        await PublishAsync(host, new Page { Heading = "Search landing" }, "search", home);
        return host;
    }

    private sealed class HostsSite : ISite
    {
        public static SiteDefinition Definition { get; } = new("main", ["en", "nb"], UrlStrategy.HostPerLocale);
    }

    private sealed class MapBlogEndpoints : IAroniaEndpoints
    {
        public void Map(IEndpointRouteBuilder endpoints) => endpoints.MapBlog();
    }

    private static Task<AroniaTestHost> StartBlogAsync(IReadOnlyDictionary<string, string?>? configuration = null, bool hostPerLocale = false) =>
        AroniaTestHost.StartAsync<StarterModel>(cms =>
        {
            if (hostPerLocale)
            {
                cms.AddSite<HostsSite>();
            }
            else
            {
                cms.AddSite<MainSite>();
            }
            cms.AddRazorSite<App>();
            cms.Services.AddSingleton<IAroniaEndpoints, MapBlogEndpoints>();
        }, configuration: configuration);

    private static async Task<(int Status, string Body)> AnswerOnAsync(AroniaTestHost host, string? hostName, string path, string scheme = "http")
    {
        using var visitor = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri($"{scheme}://localhost/") };
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (hostName is not null)
        {
            request.Headers.Host = hostName;
        }
        using var response = await visitor.SendAsync(request, Ct);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<string> GetOnAsync(AroniaTestHost host, string? hostName, string path, string scheme = "http")
    {
        var (status, body) = await AnswerOnAsync(host, hostName, path, scheme);
        Assert.True(status is >= 200 and < 300, $"{hostName ?? "localhost"}{path} answered {status}: {body}");
        return body;
    }

//#endif
    [Fact]
    public async Task Publishing_a_post_queues_the_announcement_job_with_its_paths()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>()
            .AddEventHandler<OnPagePublished>()
            .AddJob<AnnouncePage, AnnouncePageInput>());
        var home = await PublishAsync(host, new FrontPage { Name = "Test blog" }, "home");
        var kitchen = await PublishAsync(host, new Category { Heading = "Kitchen" }, "kitchen", home);
        var post = await PublishAsync(host, new Post { Heading = "A loaf", Summary = "It rises.", PublishedOn = new(2027, 2, 1), Category = kitchen }, "a-loaf");

        // Test hosts run the web role only: run the handlers and the jobs as the worker would.
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);

        // One run per published page: the handler reacts to whatever page types the project has.
        var job = JsonNode.Parse(await host.Authoring.GetStringAsync(new Uri("jobs/pages.announce", UriKind.Relative), Ct))!;
        var runs = job["runs"]!.AsArray();
        Assert.Equal(3, runs.Count);
        Assert.All(runs, run => Assert.Equal("succeeded", (string?)run!["state"]));
        var postRun = Assert.Single(runs, run => (string?)run!["input"]!["entry"] == post.ToString());
        Assert.Equal("/posts/a-loaf", (string?)postRun!["input"]!["paths"]![0]);
    }

    private static async Task<Guid> PublishAsync<T>(AroniaTestHost host, T value, string slug, Guid? parent = null) where T : class
    {
        var created = await host.CreateAsync(value, slug: slug, parent: parent, site: MainSite.Definition);
        await host.PublishAsync(created.Entry.Id);
        return created.Entry.Id;
    }
//#if (razor)

    private static async Task<string> GetAsync(AroniaTestHost host, string path)
    {
        using var visitor = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri("http://localhost/") };
        return await visitor.GetStringAsync(new Uri(path, UriKind.Relative), Ct);
    }

    private static async Task<int> StatusAsync(AroniaTestHost host, string path)
    {
        using var visitor = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri("http://localhost/") };
        using var response = await visitor.GetAsync(new Uri(path, UriKind.Relative), Ct);
        return (int)response.StatusCode;
    }

    private static async Task<(int Status, string CacheTag)> AnswerAsync(AroniaTestHost host, string path)
    {
        using var visitor = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri("http://localhost/") };
        using var response = await visitor.GetAsync(new Uri(path, UriKind.Relative), Ct);
        var tag = response.Headers.TryGetValues("Cache-Tag", out var values) ? string.Join(",", values) : "";
        return ((int)response.StatusCode, tag);
    }

    private static int Occurrences(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }
//#endif
}
