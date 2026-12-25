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
    private readonly string? _folder;

    private SqliteHost(WebApplication app, string path, string? folder) => (_app, Path, _folder, Query) = (app, path, folder, app.GetTestClient());

    /// <summary>The database file.</summary>
    public string Path { get; }

    public HttpClient Query { get; }

    public IServiceProvider Services => _app.Services;

    public IStorage Storage => Services.GetRequiredService<IStorage>();

    public OperationExecutor Executor => Services.GetRequiredService<OperationExecutor>();

    /// <param name="sqlite">Changes the storage's options.</param>
    /// <param name="path">A database that is there already, and stays; without it the host makes one with a root page.</param>
    /// <param name="fallback">Serves the main site in canonical fallback mode, so English-only pages have Norwegian fallback routes.</param>
    /// <param name="model">Registers another content model and its sites instead of the sample's; the host then makes no root page.</param>
    public static async Task<SqliteHost> StartAsync(Action<AroniaBuilder>? configure = null, IEnumerable<KeyValuePair<string, string?>>? settings = null,
        Action<SqliteStorageOptions>? sqlite = null, string? path = null, bool fallback = false, Action<AroniaBuilder>? model = null)
    {
        var folder = path is null ? Directory.CreateTempSubdirectory("aronia-sqlite-").FullName : null;
        path ??= System.IO.Path.Combine(folder!, "aronia.db");
        // As AroniaTestHost: appsettings files aren't watched, which would take an inotify instance per host.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", Args = ["--hostBuilder:reloadConfigOnChange=false"] });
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
            if (model is not null)
            {
                model(cms.UseSqlite(path, sqlite));
            }
            else if (fallback)
            {
                cms.UseSqlite(path, sqlite).AddContentModel<FallbackExampleModel>().AddSite<CanonicalMainSite>();
            }
            else
            {
                cms.UseSqlite(path, sqlite).AddContentModel<ExampleModel>().AddSite<MainSite>();
            }
            configure?.Invoke(cms);
        });
        var app = builder.Build();
        app.MapAronia();
        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            Delete(folder);
            throw;
        }
        var host = new SqliteHost(app, path, folder);
        if (folder is not null && model is null)
        {
            host.Home = await host.PublishPageAsync("home", null);
        }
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
        Delete(_folder);
    }

    private static void Delete(string? folder)
    {
        if (folder is not null)
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
