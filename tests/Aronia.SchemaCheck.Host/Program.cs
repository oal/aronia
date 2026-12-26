using Aronia.AspNetCore;
using Aronia.Postgres;
using Aronia.Schema.Check.Host;
using Aronia.SchemaCheck.Model;
using Aronia.Sqlite;
using Microsoft.Extensions.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHostedService<BeforeHostedService>();
builder.AddAronia(cms =>
{
    if (Environment.GetEnvironmentVariable("ARONIA_TEST_CONFIG_THROW") == "1")
    {
        throw new ArgumentException("site setting is bad", "own");
    }
    var database = builder.Configuration.GetConnectionString("aronia") ?? throw new InvalidOperationException("Set ConnectionStrings:aronia.");
    const string sqlite = "Data Source=";
    (database.StartsWith(sqlite, StringComparison.OrdinalIgnoreCase) ? cms.UseSqlite(database[sqlite.Length..]) : cms.UsePostgres(database))
        .AddContentModel<SlowModel>()
        .AddSite<MainSite>();
    if (Environment.GetEnvironmentVariable("ARONIA_TEST_EMPTY_BLOBS") == "1")
    {
        cms.UseFileSystemBlobs("");
    }
    else if (Environment.GetEnvironmentVariable("ARONIA_TEST_BLOBS_ROOT") is { Length: > 0 } blobs)
    {
        cms.UseFileSystemBlobs(blobs);
    }
});
builder.Services.AddSingleton<IAroniaEndpoints>(_ => new TestEndpoint());
builder.Services.AddHostedService<TestHostedService>();
if (Environment.GetEnvironmentVariable("ARONIA_TEST_LIFETIME_AFTER") == "1")
{
    builder.Services.AddSingleton<IHostLifetime, TestLifetime>();
}
var app = builder.Build();
if (Environment.GetEnvironmentVariable("ARONIA_TEST_SKIP_MAP") != "1")
{
    var mapped = app.MapAronia();
    if (mapped is null)
    {
        throw new InvalidOperationException("MapAronia returned nothing.");
    }
    mapped.MapGet("/probe", () => "ok");
}
app.Run();

namespace Aronia.Schema.Check.Host
{
    internal sealed class TestEndpoint : IAroniaEndpoints
    {
        public TestEndpoint()
        {
            if (Environment.GetEnvironmentVariable("ARONIA_TEST_ENDPOINT_MUST_NOT_RESOLVE") == "1")
            {
                throw new InvalidOperationException("MapAronia resolved its endpoints during a schema check.");
            }
        }

        public void Map(IEndpointRouteBuilder endpoints)
        {
        }
    }

    internal sealed class BeforeHostedService : BackgroundService
    {
        public BeforeHostedService()
        {
            if (Environment.GetEnvironmentVariable("ARONIA_TEST_HOSTED_BEFORE_MUST_NOT_RESOLVE") == "1")
            {
                throw new InvalidOperationException("A hosted service registered before AddAronia was resolved during a schema check.");
            }
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }

    internal sealed class TestLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}


namespace Aronia.Schema.Check.Host
{
    internal sealed class TestHostedService : BackgroundService
    {
        public TestHostedService()
        {
            if (Environment.GetEnvironmentVariable("ARONIA_TEST_HOSTED_SERVICE_MUST_NOT_RESOLVE") == "1")
            {
                throw new InvalidOperationException("A hosted service was resolved during a schema check.");
            }
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }
}
