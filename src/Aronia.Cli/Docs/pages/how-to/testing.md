# Test your site

Run integration tests on a real host and a cloned database per test.

> **At a glance**
>
> `Aronia.Testing` runs .NET tests in-process against a real database and fake clock without mocks. For Playwright tests of a front end, see [Test a front end with Playwright](/docs/how-to/test-a-front-end).
>
> - `AroniaTestHost.StartAsync<TModel>` skips `Program.cs`, so register sites, handlers, and jobs in the callback when you [start a host](/docs/how-to/testing#start-a-host), and keep it deterministic for the shared template database.
> - PostgreSQL starts automatically in a container unless you call `AroniaSqlite.UseInTests()` to [test on SQLite](/docs/how-to/testing#test-on-sqlite) or `ARONIA_TEST_POSTGRES` names a server you run; a test that names a PostgreSQL server still runs on PostgreSQL after `UseInTests()`. [How PostgreSQL is provided](/docs/ref/testing#how-postgresql-is-provided) lists the environment variables.
> - The test host runs only the `web` role by default, so trigger [scheduled publishing](/docs/how-to/testing#control-time-and-scheduled-publishing), [event handlers and jobs](/docs/how-to/testing#run-event-handlers-and-jobs), and search indexing directly in tests.
> - [Seed content](/docs/how-to/testing#seed-content) with `CreateAsync` and `PublishAsync`, or build a typed plan; `host.Query` reads published content back in [Read it back](/docs/how-to/testing#read-it-back).

Aronia sites are tested against a real host and a real database, not mocks: PostgreSQL by default, or [SQLite](/docs/how-to/testing#test-on-sqlite) if that is what your site uses. This guide shows how to test your site with `Aronia.Testing`: start an in-process host per test, seed content, read it back, control time, and run event handlers and jobs. For a JavaScript front end, see [Test a front end with Playwright](/docs/how-to/test-a-front-end), which uses `@aronia-cms/testing` to give each worker its own changeset on a running host.

This guide uses the project from [Create a project](/docs/tutorial/create-a-project), named `Example`, and the starter's model (`StarterModel`, `MainSite`, and its `Page` type). Use your own names and types in their place.

## The test project you start with

`dotnet new aronia` creates a test project next to the host, `Example.Tests`. It references the model and the host projects, plus `Aronia.Testing`, `xunit.v3`, `xunit.runner.visualstudio`, and the test SDK. Its `SiteTests.cs` has two working tests by default: a published page resolving on the Query API and an event handler queuing a job. It has three with `--frontend razor` (adding a page rendered by its Razor template), and twelve with `--starter blog` and `--frontend razor`.

Run them like any .NET tests. Unless the project uses SQLite or `ARONIA_TEST_POSTGRES` names a server you run, you need Podman or Docker, as `dotnet aronia dev` does:

```sh
dotnet test
```

## Start a host

Each test starts its own host and disposes it at the end:

```csharp
using System.Text.Json.Nodes;
using Aronia.Testing;
using Example.Model;

public sealed class SiteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_published_page_resolves_on_the_query_api()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>());
        // The first page of a site is its front page ("/"); the next goes under it.
        var home = await host.CreateAsync(new Page { Heading = "Home" }, MainSite.Definition, slug: "home");
        await host.PublishAsync(home.Entry.Id);
        var hello = await host.CreateAsync(new Page { Heading = "Hello" }, MainSite.Definition, slug: "hello", parent: home.Entry.Id);
        await host.PublishAsync(hello.Entry.Id);

        var resolved = JsonNode.Parse(await host.Query.GetStringAsync(new Uri("sites/main/resolve?path=/hello", UriKind.Relative), Ct))!;
        Assert.Equal("Hello", (string?)resolved["entry"]!["fields"]!["heading"]);
    }
}
```

> **Warning: The test host does not run Program.cs**
>
> The test host does not run your `Program.cs`. It maps `MapAronia()` only, so endpoints you map yourself in `Program.cs` are not there.

`StartAsync<TModel>` adds the content model automatically, and the `configure` callback registers everything else the test needs: sites, `AddRazorSite<App>()`, event handlers, and jobs. The callback also runs once to build the template database, so keep it deterministic.

The host runs with `Aronia:Environment` set to `development` and gives you `Authoring` and `Query` API clients, `ExecuteAsync` and `ExecuteConfirmedAsync`, the fake `Clock`, `Services`, the database `ConnectionString`, `CreateHandler()`, and `RemoteAddress`. [Aronia.Testing](/docs/ref/testing) lists every parameter and member, and how PostgreSQL is provided.

## Test on SQLite

If your site uses [SQLite storage](/docs/how-to/sqlite), run its tests on SQLite too. Call `AroniaSqlite.UseInTests()` once, before the first host starts:

```csharp
using System.Runtime.CompilerServices;
using Aronia.Testing;

internal static class Storage
{
    [ModuleInitializer]
    internal static void Use() => AroniaSqlite.UseInTests();
}
```

Each test host then gets its own SQLite file, and no container starts. Projects made with `--storage sqlite` already have this.

## Seed content

For a few entries, create them from your C# types and publish them through the executor:

```csharp
var home = await host.CreateAsync(new Page { Heading = "Home", Summary = "The first page." }, MainSite.Definition, slug: "home");
await host.PublishAsync(home.Entry.Id);
```

`CreateAsync` writes a draft as the local developer; `PublishAsync` publishes it. For more than that, build a typed [plan](/docs/topics/plans) and apply it in one changeset:

```csharp
using Aronia.Plans;

var plan = host.Plan("Seed the site");
var home = plan.Create("home", new Page { Heading = "Home" }, MainSite.Definition, slug: "home");
plan.Create("about", new Page { Heading = "About", Summary = "Who we are" }, MainSite.Definition, parent: home, slug: "about");

var result = await host.ApplyAsync(plan.Publish());
Assert.True(result.Published);
Assert.Equal(plan.IdOf("about"), result.Steps[1].Entry);
```

Each step's entry ID is derived from the plan's namespace and the step's key (`plan.IdOf("about")`), so applying the same plan again changes nothing. Pass a namespace (`host.Plan(title, ns)`) to choose the namespace yourself. Without one, the namespace is derived from the title, so IDs are still stable as long as the title is unchanged. Without `Publish()`, the plan's changeset is left open for the test to review, schedule, or publish. `ApplyAsync` also takes a plan document (`PlanDocument`), and `dryRun: true` applies nothing.

Any other operation runs through `ExecuteAsync`, with the operation types from `Aronia.Operations.*`, or over HTTP through `host.Authoring`.

## Read it back

After the plan above, `host.Query` reads what an anonymous visitor would, as JSON from the [Query API](/docs/ref/query-api):

```csharp
var resolved = JsonNode.Parse(await host.Query.GetStringAsync(new Uri("sites/main/resolve?path=/about", UriKind.Relative), Ct))!;
Assert.Equal("entry", (string?)resolved["kind"]);
```

To read typed entries as a Razor template does, open a reader from the host's services:

```csharp
using Aronia.Reading;
using Microsoft.Extensions.DependencyInjection;

var site = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main" }, cancellationToken: Ct);
var children = await site.Query<Page>().Where("parent", plan.IdOf("home")).ToListAsync(Ct);
Assert.Equal(["About"], children.Select(c => c.Entry.Heading));
```

`host.Authoring` reads drafts and changesets, as the admin does.

## Control time and scheduled publishing

Every timestamp comes from `host.Clock`, a `FakeTimeProvider`. Advance it to test time-dependent behavior.

> **Warning: Scheduled publishing does not run on its own**
>
> Because the test host runs only the `web` role, background schedules do not run automatically. Run the scheduled publisher directly after advancing the clock.

In this example, a changeset updates the published front page one hour later:

```csharp
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Microsoft.Extensions.DependencyInjection;

var tomorrow = await host.ExecuteAsync(new CreateChangeset { Title = "Tomorrow" });
await host.ExecuteAsync(new UpdateEntry { Entry = plan.IdOf("home"), Changeset = tomorrow.Id, Set = new JsonObject { ["heading"] = "Tomorrow's heading" } });
await host.ExecuteAsync(new ScheduleChangeset { Changeset = tomorrow.Id, PublishAt = host.Clock.GetUtcNow().AddHours(1) });

var publisher = host.Services.GetRequiredService<ScheduledPublisher>();
Assert.Equal(0, await publisher.RunDueAsync(Ct));   // not due yet

host.Clock.Advance(TimeSpan.FromHours(1));
Assert.Equal(1, await publisher.RunDueAsync(Ct));   // the one due changeset was handled
```

To run the real worker loop instead, pass `configuration: new Dictionary<string, string?> { ["Aronia:Roles"] = "web,worker" }`. Its loops tick on the fake clock, so a test advances the clock in small steps until what it waits for has happened.

## Run event handlers and jobs

[Event handlers](/docs/topics/event-handlers) and [jobs](/docs/topics/jobs) also run on the worker, which the test host doesn't run. Run them yourself, as the starter's test does:

```csharp
using Aronia.Jobs;
using Example.Cms.Reactions;
using Microsoft.Extensions.DependencyInjection;

await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>()
    .AddEventHandler<OnPagePublished>()
    .AddJob<AnnouncePage, AnnouncePageInput>());
var home = await host.CreateAsync(new Page { Heading = "Home" }, MainSite.Definition, slug: "home");
await host.PublishAsync(home.Entry.Id);

await host.RunEventHandlersAsync(cancellationToken: Ct);                       // every handler, over every event so far
await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);    // the jobs they queued

var job = JsonNode.Parse(await host.Authoring.GetStringAsync(new Uri("jobs/pages.announce", UriKind.Relative), Ct))!;
Assert.Equal("succeeded", (string?)job["runs"]![0]!["state"]);
```

`RunEventHandlersAsync("pages.published")` runs one handler by name and returns how many events were handled. A test host's handlers start at the point where the host started, so they see only the events the test makes.

> **Warning: Wait before asserting event output**
>
> `WaitForEventsAsync()` waits until every event committed so far is readable. Event consumers read only up to the oldest open transaction on the server, so in a parallel test run another test's open transaction can briefly delay visibility of newly committed events. Call it before running any other event consumer directly and asserting its output.

The search index is updated on the worker too. Run `host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct)` (from `Aronia.Search`) before testing a search.

## Restart the host or start a replica

- `RestartAsync()` stops the host and starts a new one over the same database, clock, and configuration, as a deploy would: startup runs the system migrations and the schema plan again. `RestartAsync(changes)` lays configuration changes over the old configuration (a `null` value clears a key), such as a staging environment opening a development database.
- `StartReplicaAsync()` starts a second host over the same database while the first keeps running. For a host that renders a Razor site, `StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "site" })` gives you a [site-only host](/docs/how-to/site-only-hosts) alongside the CMS. Dispose the replica before the first host.

> **Note: Dispose the new host after RestartAsync()**
>
> After `RestartAsync()`, the new host owns the database, so dispose the new host, not the old one. A replica from `StartReplicaAsync()` does not own the database, so dispose the replica before the first host, as above.

## Test a Razor site

A Razor site renders inside the host, so a test asks the host for the page and checks the HTML. Register the site with `AddRazorSite<App>()` in `configure`, then send requests through `host.CreateHandler()`:

```csharp
using Aronia.Razor;
using Example.Cms;

[Fact]
public async Task A_published_page_is_rendered_by_its_template()
{
    await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms.AddSite<MainSite>().AddRazorSite<App>());
    var home = await host.CreateAsync(new Page { Heading = "Home", Summary = "The first page." }, MainSite.Definition, slug: "home");
    await host.PublishAsync(home.Entry.Id);

    using var visitor = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri("http://localhost/") };
    var page = await visitor.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
    Assert.Contains("<h1>Home</h1>", page, StringComparison.Ordinal);
}
```

Configure production settings when the test depends on them, such as `Aronia:Sites:main:Origin` in `configuration` for absolute URLs. To test custom endpoints such as [page endpoints](/docs/how-to/razor-front-end#page-endpoints), register an `IAroniaEndpoints` implementation (from `Aronia.AspNetCore`) as a singleton in `configure` (`cms.Services.AddSingleton<IAroniaEndpoints, MyEndpoints>()`); `MapAronia()` will then map it. Static assets from `MapStaticAssets()` are not served by the test host.

Code that reads content instead of rendering HTML, such as a docs search helper, can be tested with a `SiteReader` from `SiteReaders` (see [Read it back](/docs/how-to/testing#read-it-back)).

For sign-in tests, `Aronia.Testing` includes `FakeOidcProvider`, `SoftwarePasskey`, and `SignInBrowser`; see [Test sign-in](/docs/ref/testing#test-sign-in) in the reference.

To run Playwright tests against a front end, see [Test a front end with Playwright](/docs/how-to/test-a-front-end).

Source: https://getaronia.com/docs/how-to/testing
