//#if (sqlite)
using System.Runtime.CompilerServices;
//#endif
using System.Text.Json.Nodes;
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
    public async Task A_published_page_resolves_on_the_query_api()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>());
        // The first page of a site is its front page ("/"); the next goes under it.
        var home = await host.CreateAsync(new Page { Heading = "Home" }, slug: "home", site: MainSite.Definition);
        await host.PublishAsync(home.Entry.Id);
        var created = await host.CreateAsync(new Page { Heading = "Hello" }, slug: "hello", parent: home.Entry.Id, site: MainSite.Definition);
        await host.PublishAsync(created.Entry.Id);

        var resolved = JsonNode.Parse(await host.Query.GetStringAsync(new Uri("sites/main/resolve?path=/hello", UriKind.Relative), Ct))!;
        Assert.Equal("entry", (string?)resolved["kind"]);
        Assert.Equal("Hello", (string?)resolved["entry"]!["fields"]!["heading"]);
    }

//#if (razor)
    [Fact]
    public async Task A_published_page_is_rendered_by_its_template()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>().AddRazorSite<App>());
        var home = await host.CreateAsync(new Page { Heading = "Home", Summary = "The first page." }, slug: "home", site: MainSite.Definition);
        await host.PublishAsync(home.Entry.Id);

        using var visitor = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri("http://localhost/") };
        var page = await visitor.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Contains("<h1>Home</h1>", page, StringComparison.Ordinal);
        Assert.Contains("<p class=\"summary\">The first page.</p>", page, StringComparison.Ordinal);
    }

//#endif
    [Fact]
    public async Task Publishing_a_page_queues_the_announcement_job_with_its_paths()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>()
            .AddEventHandler<OnPagePublished>()
            .AddJob<AnnouncePage, AnnouncePageInput>());
        var home = await host.CreateAsync(new Page { Heading = "Home" }, slug: "home", site: MainSite.Definition);
        await host.PublishAsync(home.Entry.Id);

        // Test hosts run the web role only: run the handlers and the jobs as the worker would.
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);

        var job = JsonNode.Parse(await host.Authoring.GetStringAsync(new Uri("jobs/pages.announce", UriKind.Relative), Ct))!;
        var run = Assert.Single(job["runs"]!.AsArray())!;
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Equal(home.Entry.Id.ToString(), (string?)run["input"]!["entry"]);
        Assert.Equal("/", (string?)run["input"]!["paths"]![0]);
    }
}
