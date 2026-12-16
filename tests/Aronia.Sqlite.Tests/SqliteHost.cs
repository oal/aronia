using System.Text.Json.Nodes;
using Example.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>The sample model on a SQLite file of its own, in process, running the web role only.</summary>
internal sealed class SqliteHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _folder;

    private SqliteHost(WebApplication app, string folder) => (_app, _folder, Query) = (app, folder, app.GetTestClient());

    public HttpClient Query { get; }

    public IServiceProvider Services => _app.Services;

    public IStorage Storage => Services.GetRequiredService<IStorage>();

    public OperationExecutor Executor => Services.GetRequiredService<OperationExecutor>();

    public static async Task<SqliteHost> StartAsync(Action<AroniaBuilder>? configure = null, IEnumerable<KeyValuePair<string, string?>>? settings = null)
    {
        var folder = Directory.CreateTempSubdirectory("aronia-sqlite-").FullName;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "development",
            ["Aronia:Roles"] = "web",
            ["Aronia:Access:Grants:note:User"] = "system:test.note",
            ["Aronia:Access:Grants:note:Roles:0"] = "admin",
        });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.AddAronia(cms =>
        {
            cms.UseSqlite(Path.Combine(folder, "aronia.db")).AddContentModel<ExampleModel>().AddSite<MainSite>();
            configure?.Invoke(cms);
        });
        var app = builder.Build();
        app.MapAronia();
        await app.StartAsync();
        var host = new SqliteHost(app, folder);
        host.Home = await host.PublishPageAsync("home", null);
        return host;
    }

    public Task<TResult> RunAsync<TResult>(IOperation<TResult> operation) => Executor.ExecuteAsync(operation, new ExecutionOptions(Actor.LocalDeveloper("tests")));

    /// <summary>The site's root page.</summary>
    public Guid Home { get; private set; }

    /// <summary>A published page with the slug as its heading too, below the root page unless a parent is given.</summary>
    public Task<Guid> PageAsync(string slug, Guid? parent = null) => PublishPageAsync(slug, parent ?? Home);

    private async Task<Guid> PublishPageAsync(string slug, Guid? parent)
    {
        var page = await RunAsync(new CreateEntry
        {
            Type = "landingPage", Site = "main", Fields = new JsonObject { ["slug"] = slug, ["heading"] = slug }, Parent = parent is { } p ? new EntryRef(p) : null,
        });
        await RunAsync(new PublishEntry { Entry = page.Entry.Id });
        return page.Entry.Id;
    }

    public async Task<string?> HeadingAsync(string path)
    {
        using var response = await Query.GetAsync(new Uri($"/api/query/v1/sites/main/resolve?path={path}", UriKind.Relative));
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        return (string?)json["entry"]?["fields"]?["heading"];
    }

    /// <summary>Counts rows on a connection of its own: what is committed.</summary>
    public async Task<long> CountAsync(string from)
    {
        await using var session = await Storage.BeginReadAsync(TestContext.Current.CancellationToken);
        return ((SqliteSession)session).Db.List("SELECT count(*) FROM " + from, r => r.GetInt64(0))[0];
    }

    /// <summary>What went wrong in the last event a handler failed on, if any is left.</summary>
    public async Task<string?> HandlerErrorAsync()
    {
        await using var session = await Storage.BeginReadAsync(TestContext.Current.CancellationToken);
        return ((SqliteSession)session).Db.List("SELECT error FROM handler_failures", r => r.GetString(0)).FirstOrDefault();
    }

    public async ValueTask DisposeAsync()
    {
        Query.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }
}
