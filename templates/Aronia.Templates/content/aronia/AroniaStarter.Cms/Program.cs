using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Mcp;
using Aronia.Media.NetVips;
//#if (!sqlite)
using Aronia.Postgres;
//#endif
//#if (razor)
using Aronia.Razor;
using AroniaStarter.Cms;
//#endif
//#if (sqlite)
using Aronia.Sqlite;
//#endif
using Aronia.Statistics;
using AroniaStarter.Cms.Reactions;
using AroniaStarter.Model;

//#if (razor)
// The Aronia host, which renders the site too: App.razor is its document, Templates/ has a component per content type.
// `aspire run` (or `aronia dev`) starts it with Postgres and the seed; the seed runs only when the database is empty, and a change to a component shows at once. At startup the
//#else
// The Aronia host. `aspire run` (or `aronia dev`) starts it with Postgres, the seed and the front end; the seed runs only when the database is empty. At startup the
//#endif
// system schema migrates and the content model's schema plan applies. AddMcp() serves the remote MCP server at /mcp
// with its OAuth flow and sign-in page: in development on this machine the local developer signs in there; people sign
// in with passkeys (invite them with aronia users invite; email goes out through Aronia:Email:Smtp) or through
// identity providers (Aronia:Identity:Oidc or Aronia:Identity:Providers, or WithOidc in the AppHost). AddAdmin() serves
// the review and approval UI at /admin: the approval links the CLI and MCP give open there. For what a production host
// needs in configuration, see https://getaronia.com/docs/how-to/deploy.

// Without an email sender, the first administrator (an address granted roles in Aronia:Access:Grants) or anyone locked
// out gets a passkey through a recovery link this command prints on the server (valid for 24 hours). The link starts
// with Aronia:Identity:Issuer, which it needs in development too (there is no request to take the address from:
// Aronia__Identity__Issuer=http://localhost:5180, say). Whoever can run it there holds everything already:
//
//   dotnet AroniaStarter.Cms.dll recovery-link you@example.com      (or: dotnet run --project AroniaStarter.Cms -- recovery-link …)
//
// Once signed in, invite others with aronia users invite (--link prints the link when there is no email sender).
//#if (sqlite)
//
// The content is in a SQLite file, data/aronia.db, with the uploads in data/blobs beside it. Data:Root moves the folder: outside
// development give it one that stays when the site is deployed again, on a local disk (Data__Root=/var/lib/aronia). In a container mount
// the folder, not the file. One process owns the file, so stop the host before its replacement starts and before recovery-link.
// A backup is made every night in data/backups (aronia jobs run storage.backup makes one now): copy that folder to another machine too.
//#endif
var recoveryLink = args is ["recovery-link", _];
var builder = WebApplication.CreateBuilder(recoveryLink ? [] : args);
//#if (sqlite)
var data = builder.Configuration["Data:Root"] ?? Path.Combine(builder.Environment.ContentRootPath, "data");
//#endif

builder.AddAronia(cms => cms
//#if (sqlite)
    .UseSqlite(Path.Combine(data, "aronia.db"))
//#else
    .UsePostgres(builder.Configuration.GetConnectionString("aronia")
        ?? throw new InvalidOperationException("Set ConnectionStrings:aronia."))
//#endif
    .AddContentModel<StarterModel>()
    .AddSite<MainSite>()
    // Uploads on the local disk. For S3 (or MinIO) or Azure Blob, add the Aronia.Blobs.S3 or Aronia.Blobs.Azure package
    // and use .UseS3Blobs() or .UseAzureBlobs() here, configured under Aronia:Blobs:S3 or Aronia:Blobs:Azure.
//#if (sqlite)
    .UseFileSystemBlobs(Path.Combine(data, "blobs"))
//#else
    .UseFileSystemBlobs(builder.Configuration["Blobs:Root"] ?? Path.Combine(builder.Environment.ContentRootPath, "data", "blobs"))
//#endif
    .UseNetVips()
    // Reacting to events: a handler decides (quickly, after a publish commits), a job does the work. See Reactions/.
    .AddEventHandler<OnPagePublished>()
    .AddJob<AnnouncePage, AnnouncePageInput>()
    .AddMcp()
    // How people and AI find and read the site, by page. Counted outside development (or with Aronia:Statistics:Enabled).
//#if (!razor)
    // The front end sends its counts with ARONIA_STATISTICS_TOKEN: a service token with the one scope statistics:collect.
//#endif
    .AddStatistics()
//#if (razor)
    .AddAdmin()
    // The site, on every address that isn't the CMS's own (/admin, /api, /mcp and the rest, where no page can be published).
    .AddRazorSite<App>(site =>
    {
//#if (blog)
        // For search engines; visitors see the front page's Name. Change both.
        site.SiteName = "Loose Ends";
//#else
        site.SiteName = "AroniaStarter";
//#endif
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
//#else
    .AddAdmin());
//#endif

// What a production host configures (the site's and CMS's origins, the trusted reverse proxies for X-Forwarded-*, and
// the rate-limit exemptions or read token a front end needs): https://getaronia.com/docs/how-to/deploy.

var app = builder.Build();
if (recoveryLink)
{
    var (link, expires) = await app.Services.IssueRecoveryLinkAsync(args[1]);
    Console.WriteLine($"Open this link to register a passkey for {args[1]} (it works once, until {expires:u}):");
    Console.WriteLine(link);
    return;
}
//#if (razor)
app.MapStaticAssets();
//#endif
//#if (blog && razor)
app.MapBlog();
//#endif
app.MapAronia();
app.Run();
