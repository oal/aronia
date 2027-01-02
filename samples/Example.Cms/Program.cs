using Example.Model;
using Example.OpeningHoursEditor;
using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Assistant;
using Aronia.Blobs.S3;
using Aronia.Forms;
using Aronia.Mcp;
using Aronia.Media.NetVips;
using Aronia.Media.Thumbnails;
using Aronia.Postgres;
using Aronia.Search.Vector;
using Aronia.Sqlite;
using Aronia.Statistics;

// The sample host. On a SQLite file, which needs nothing else, with the uploads beside it (data/ is ignored by git):
//
//   ConnectionStrings__aronia="Data Source=data/aronia.db" dotnet run --project samples/Example.Cms
//
// or on Postgres, the default here (see samples/AGENTS.md, "Running the sample site"):
//
//   podman run -d --name aronia-pg -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_example -p 127.0.0.1:5432:5432 docker.io/library/postgres:18
//   ConnectionStrings__aronia="Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=aronia_example" dotnet run --project samples/Example.Cms
//
// No credentials are committed: ConnectionStrings:aronia and Aronia:Authoring:DevelopmentToken come from the environment.
//
// The system schema migrates and the content model's schema plan applies at startup. Uploads are kept under
// data/blobs (Blobs:Root overrides it), or in S3 (or MinIO) when Aronia:Blobs:S3:Bucket is set, and images are rendered
// with NetVips. AddMcp() serves the remote MCP server at
// /mcp with its OAuth flow and sign-in page: passkeys for built-in users (aronia users invite; in development the
// invitation email goes to the log), identity providers (Aronia:Identity:Oidc, Aronia:Identity:Providers), and in
// development on this machine, without a provider, the local developer. AddAdmin() serves the review and approval
// UI at /admin (the approval links the CLI and MCP give open there), signing people in through the same pages.

// Host code's bootstrap (docs/spec/09-security.md#identity): a user's first token on a host where nobody can sign in yet
// (outside development the local developer can't act), for a user granted roles in Aronia:Access:Grants:
//
//   dotnet run --project samples/Example.Cms -- bootstrap-token ops@example.com "Deploy" admin
//
// And a recovery link, printed instead of emailed (no email sender needed), valid for 24 hours: the first administrator's
// passkey (an address granted roles in Aronia:Access:Grants), or anyone locked out. Whoever runs this on the server
// already holds everything. It needs Aronia:Identity:Issuer, which the link starts with, in development too (there is
// no request to take the address from): Aronia__Identity__Issuer=http://localhost:5180 for this sample.
//
//   dotnet run --project samples/Example.Cms -- recovery-link ops@example.com
var bootstrap = args is ["bootstrap-token", _, _, ..];
var recoveryLink = args is ["recovery-link", _];
var builder = WebApplication.CreateBuilder(bootstrap || recoveryLink ? [] : args);

builder.AddAronia(cms =>
{
    var database = builder.Configuration.GetConnectionString("aronia") ?? throw new InvalidOperationException("Set ConnectionStrings:aronia.");
    // "Data Source=<file>" keeps the content in a SQLite file instead of Postgres (Aronia.Sqlite: for small sites in one process).
    const string sqlite = "Data Source=";
    (database.StartsWith(sqlite, StringComparison.OrdinalIgnoreCase) ? cms.UseSqlite(database[sqlite.Length..]) : cms.UsePostgres(database))
        .AddContentModel<ExampleModel>()
        // Both sites: the shop's own (main) and its help centre (docs), each on its host name (Aronia:Sites:{site}:Origin).
        .AddSite<MainSite>()
        .AddSite<DocsSite>()
        .UseNetVips()
        // Thumbnails of PDFs and videos in the media library, where pdftoppm and ffmpeg are installed.
        .UseThumbnails()
        .AddMcp()
        .AddAdmin()
        // The rule the landing page's opening hours keep.
        .AddValidator<LandingPage, OpeningHoursCheck>();
    // Blobs in S3 or an S3-compatible store when configured (Aronia:Blobs:S3: Bucket, ServiceUrl, Region, ...; credentials
    // from the AWS chain), else on the local disk.
    if (builder.Configuration["Aronia:Blobs:S3:Bucket"] is { Length: > 0 })
    {
        cms.UseS3Blobs();
    }
    else
    {
        cms.UseFileSystemBlobs(builder.Configuration["Blobs:Root"] ?? Path.Combine(builder.Environment.ContentRootPath, "data", "blobs"));
    }
    // Vector and hybrid search (search?mode=semantic|hybrid), off unless configured: it needs pgvector in Postgres and an
    // embedding provider, Ollama locally (README, "Vector search"):
    //   Aronia__Search__Vector__Provider=ollama Aronia__Search__Vector__Model=nomic-embed-text Aronia__Search__Vector__Dimensions=768
    if (builder.Configuration["Aronia:Search:Vector:Model"] is { Length: > 0 })
    {
        cms.AddVectorSearch();
    }
    // The admin assistant (docs/spec/08-agents.md#the-admin-assistant-m22), off unless a model is configured, in user
    // secrets or the environment, never in a committed file (the key):
    //   Aronia__Assistant__Models__default__Protocol=anthropic Aronia__Assistant__Models__default__Model=claude-opus-5-5
    //   Aronia__Assistant__Models__default__ApiKey=...
    if (builder.Configuration.GetSection("Aronia:Assistant:Models").GetChildren().Any())
    {
        cms.AddAssistant();
    }
    // How people and AI find and read the sites, by page (docs/spec/10-platform.md#statistics). It counts outside development, or with
    // Aronia:Statistics:Enabled; the front end sends its counts with a token that can do nothing else (ARONIA_STATISTICS_TOKEN).
    cms.AddStatistics();
    // Forms editors build, with their submissions, inbox, export and recipients in the admin.
    // In development appsettings.Development.json gives the sample's admin role forms.readSubmissions
    // (which * does not stand for), so the Forms inbox can be opened when running the sample locally.
    cms.AddForms();
    // An editor of its own for the landing page's opening hours, and a section (samples/Example.OpeningHoursEditor). Sections
    // are listed in the order they are registered.
    cms.AddOpeningHours();
    // A demonstration event handler and job with input for the admin's System section (Reactions.cs), off by default.
    if (builder.Configuration.GetValue<bool>("Example:Reactions:Enabled"))
    {
        cms.AddEventHandler<Example.Cms.DemoPublishHandler>().AddJob<Example.Cms.DemoReportJob, Example.Cms.DemoReportInput>();
    }
});

// In production, behind a proxy, name it (docs/spec/09-security.md#identity): Aronia:ForwardedHeaders:KnownProxies
// (addresses) and Aronia:ForwardedHeaders:KnownNetworks (CIDR), e.g. Aronia__ForwardedHeaders__KnownProxies__0=10.0.0.10;
// only those may set the client's address and scheme. Let the front end's servers through the rate limits, which count
// anonymous requests per address outside development (loopback too): Aronia:RateLimits:ExemptNetworks (["10.0.1.0/24"])
// or a read token for the front end (arr_).

var app = builder.Build();
if (bootstrap)
{
    string[] scopes = args.Length > 3 ? args[3..] : ["admin"];
    Console.WriteLine(await app.Services.IssueUserTokenAsync(args[1], args[2], scopes));
    return;
}
if (recoveryLink)
{
    var (link, expires) = await app.Services.IssueRecoveryLinkAsync(args[1]);
    Console.WriteLine($"Open this link to register a passkey for {args[1]} (it works once, until {expires:u}):");
    Console.WriteLine(link);
    return;
}
app.MapAronia();
app.Run();
