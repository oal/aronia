using System.Text.Json.Nodes;
using Example.Model;
using Example.OpeningHoursEditor;
using Example.Razor;
using Example.Razor.Templates;
using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Media.NetVips;
using Aronia.Postgres;
using Aronia.Razor;
using Aronia.Sqlite;
using Aronia.Statistics;
using Aronia.Forms;
using Aronia.Forms.Razor;

// The checklist's item is edited in the admin, not drawn by a site template.
[assembly: WithoutView(typeof(ChecklistItem))]

// The sample site in Razor: the CMS, its admin and the site in one process, without Node. It is the same site as
// samples/web (TanStack Start), from the same model, content and database, so the two can be read side by side and run at the
// same time. Start Postgres as samples/Example.Cms/Program.cs says, then
//
//   ConnectionStrings__aronia="Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=aronia_example" dotnet watch --project samples/Example.Razor   # the site at http://localhost:5190, the admin at /admin
//   cd samples && dotnet run --project ../src/Aronia.Cli -- login --env http://localhost:5190
//   dotnet run --project ../src/Aronia.Cli -- seed --env http://localhost:5190
//
// App.razor is the site's document, Layouts what is around every page, Templates one Razor component per page type, and
// Components one per component type and the pieces they share.

// A user's first token where nobody can sign in yet, as samples/Example.Cms/Program.cs explains:
//   dotnet run --project samples/Example.Razor -- bootstrap-token ops@example.com "Deploy" admin
var bootstrap = args is ["bootstrap-token", _, _, ..];
var builder = WebApplication.CreateBuilder(bootstrap ? [] : args);

// As in samples/Example.Cms: "Data Source=<file>" is a SQLite file, which one process owns, so stop that sample before this one.
const string sqlite = "Data Source=";
var database = builder.Configuration.GetConnectionString("aronia") ?? throw new InvalidOperationException("Set ConnectionStrings:aronia.");

builder.AddAronia(cms => (database.StartsWith(sqlite, StringComparison.OrdinalIgnoreCase) ? cms.UseSqlite(database[sqlite.Length..]) : cms.UsePostgres(database))
    .AddContentModel<ExampleModel>()
    // Both sites, each answered at its own host name (Aronia:Sites:{site}:Origin).
    .AddSite<MainSite>()
    .AddSite<DocsSite>()
    .UseNetVips()
    // The uploads of samples/Example.Cms, which has the same database.
    .UseFileSystemBlobs(builder.Configuration["Blobs:Root"] ?? Path.Combine(builder.Environment.ContentRootPath, "..", "Example.Cms", "data", "blobs"))
    .AddAdmin()
    // An editor of its own for the landing page's opening hours (samples/Example.OpeningHoursEditor), and the rule the hours keep.
    .AddOpeningHours()
    .AddValidator<LandingPage, OpeningHoursCheck>()
    // How people and AI find and read the site, by page. Counted outside development, or with Aronia:Statistics:Enabled.
    .AddStatistics()
    // Forms editors build, drawn by the package's Razor views and posted to /__aronia/form.
    // In development appsettings.Development.json gives the sample's admin role forms.readSubmissions
    // (which * does not stand for), so the Forms inbox can be opened when running the sample locally.
    .AddForms()
    .AddRazorForms()
    .AddRazorSite<App>(site =>
    {
        // For the structured data in every page's head.
        site.SiteName = "Halvard Outdoor";
        site.Organization = new JsonObject { ["@type"] = "Organization", ["name"] = "Halvard Outdoor" };
        site.HiddenFromSearch = SearchEngines.HiddenAsync;
        // What the pages may load beyond this site: their Content-Security-Policy. The browser blocks everything else, inline scripts too,
        // and says so in its console. A script from elsewhere needs its address here, and in Connect too if it sends anything home.
        // Images over https are always allowed.
        site.ContentSecurity = new()
        {
            Scripts = [], // "https://plausible.io"
            Connect = [], // "https://plausible.io"
            Frames = [], // "https://www.youtube-nocookie.com"
        };
        // Who may show this site in a frame, beside the site itself.
        site.FrameAncestors = []; // "https://partner.example.com"
    }));

var app = builder.Build();
if (bootstrap)
{
    Console.WriteLine(await app.Services.IssueUserTokenAsync(args[1], args[2], args.Length > 3 ? args[3..] : ["admin"]));
    return;
}
app.MapStaticAssets();
// The CMS's own addresses (/api, /admin, …) and, behind every other endpoint, the site's pages, sitemap.xml and robots.txt.
app.MapAronia();
app.MapMethods("/search", ["GET", "HEAD"], (string? q) => new SitePageResult<SearchPage>(new { Query = q }));
app.Run();
