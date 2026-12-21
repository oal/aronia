//#if (sqlite)
using System.Runtime.CompilerServices;
//#endif
using System.Text.Json.Nodes;
using Aronia;
using Aronia.Jobs;
//#if (razor)
using Aronia.Razor;
//#endif
using Aronia.Testing;
//#if (razor)
using AroniaStarter.Cms;
//#endif
using AroniaStarter.Cms.Reactions;
using AroniaStarter.Model;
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
//#endif
}
