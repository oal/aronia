using Bench.Model;
using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Media.NetVips;
using Aronia.Postgres;
#if SQLITE
using Aronia.Sqlite;
#endif
#if RAZOR
using Aronia.Razor;
using Bench.Site;
#endif

// The benchmark site: one host for every release it is published on. Two constants say what the checkout has: RAZOR from
// preview.4 and SQLITE from preview.9. The admin is at /admin; bootstrap-token makes a first token.
var bootstrap = args is ["bootstrap-token", _, _, ..];
var builder = WebApplication.CreateBuilder(bootstrap ? [] : args);
var database = builder.Configuration.GetConnectionString("aronia")
    ?? throw new InvalidOperationException("Set ConnectionStrings:aronia.");

builder.AddAronia(cms =>
{
#if SQLITE
    const string sqlite = "Data Source=";
    if (database.StartsWith(sqlite, StringComparison.OrdinalIgnoreCase))
    {
        cms.UseSqlite(database[sqlite.Length..]);
    }
    else
    {
        cms.UsePostgres(database);
    }
#else
    cms.UsePostgres(database);
#endif
    cms.AddContentModel<BenchModel>()
        .AddSite<MainSite>()
        .UseNetVips()
        .UseFileSystemBlobs(builder.Configuration["Blobs:Root"] ?? Path.Combine(builder.Environment.ContentRootPath, "data", "blobs"))
        .AddAdmin();
#if RAZOR
    cms.AddRazorSite<App>(site =>
    {
        site.SiteName = "Bench site";
    });
#endif
});

var app = builder.Build();
if (bootstrap)
{
    string[] scopes = args.Length > 3 ? args[3..] : ["admin"];
    Console.WriteLine(await app.Services.IssueUserTokenAsync(args[1], args[2], scopes));
    return;
}
app.MapAronia();
app.Run();
