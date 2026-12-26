using Aronia.AspNetCore;
using Aronia.Postgres;
using Aronia.Schema.Check.Host;
using Aronia.SchemaCheck.Model;
using Aronia.Sqlite;

var builder = WebApplication.CreateBuilder(args);
builder.AddAronia(cms =>
{
    var database = builder.Configuration.GetConnectionString("aronia") ?? throw new InvalidOperationException("Set ConnectionStrings:aronia.");
    const string sqlite = "Data Source=";
    (database.StartsWith(sqlite, StringComparison.OrdinalIgnoreCase) ? cms.UseSqlite(database[sqlite.Length..]) : cms.UsePostgres(database))
        .AddContentModel<SlowModel>()
        .AddSite<MainSite>();
});
builder.Services.AddSingleton<IAroniaEndpoints>(_ => new TestEndpoint());
builder.Services.AddHostedService<TestHostedService>();
var app = builder.Build();
var mapped = app.MapAronia();
if (mapped is null)
{
    throw new InvalidOperationException("MapAronia returned nothing.");
}
mapped.MapGet("/probe", () => "ok");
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
