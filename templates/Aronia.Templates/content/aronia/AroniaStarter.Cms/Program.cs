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
using AroniaStarter.Cms.Reactions;
using AroniaStarter.Model;

//#if (razor)
// The Aronia host, which renders the site too: App.razor is its document, Templates/ has a component per content type.
// `aspire run` (or `aronia dev`) starts it with Postgres and the seed, and a change to a component shows at once. At startup the
//#else
// The Aronia host. `aspire run` (or `aronia dev`) starts it with Postgres, the seed and the front end. At startup the
//#endif
// system schema migrates and the content model's schema plan applies. AddMcp() serves the remote MCP server at /mcp
// with its OAuth flow and sign-in page: in development on this machine the local developer signs in there; people sign
// in with passkeys (invite them with aronia users invite; email goes out through Aronia:Email:Smtp) or through
// identity providers (Aronia:Identity:Oidc or Aronia:Identity:Providers, or WithOidc in the AppHost). Outside
// development set the host's public URL (Aronia:Identity:Issuer; the host doesn't start without it). AddAdmin() serves
// the review and approval UI at /admin: the approval links the CLI and MCP give open there.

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
//#if (razor)
    .AddAdmin()
    // The site, on every address that isn't the CMS's own (/admin, /api, /mcp and the rest, where no page can be published).
//#if (blog)
    // SiteName is for search engines; visitors see the front page's Name. Change both.
    .AddRazorSite<App>(site => site.SiteName = "Loose Ends"));
//#else
    .AddRazorSite<App>(site => site.SiteName = "AroniaStarter"));
//#endif
//#else
    .AddAdmin());
//#endif

//#if (razor)
// Outside development name the site's address, for absolute URLs, the sitemap and search engines, and better still give the
// CMS a host name of its own: scripts on the site's pages then can't reach the admin, and its addresses are free for pages.
//
//   "Aronia": { "Sites": { "main": { "Origin": "https://www.example.com", "Indexable": true } },
//               "Admin": { "Origin": "https://cms.example.com" }, "Identity": { "Issuer": "https://cms.example.com" } }
//
//#endif
// Behind a reverse proxy or load balancer, the per-IP throttles (recovery requests, password attempts) and the rate
// limits need the client's address, not the proxy's. Name your proxies, and only they may set it (X-Forwarded-For and
// -Proto), in appsettings.Production.json or the environment:
//
//   "Aronia": { "ForwardedHeaders": { "KnownProxies": [ "10.0.0.10" ], "KnownNetworks": [ "10.0.2.0/24" ] } }
//   Aronia__ForwardedHeaders__KnownProxies__0=10.0.0.10
//
//#if (razor)
// Outside development the rate limits are on and count anonymous requests per address, loopback included (a proxy on
// the same machine would otherwise switch them off for everyone); a page counts once, for its visitor. Kestrel on a
//#else
// Outside development the rate limits are on and count anonymous requests per address, loopback included (a proxy on
// the same machine would otherwise switch them off for everyone), so the front end's server-side rendering, which reads anonymously from a few addresses, needs one of:
//
//   "Aronia": { "RateLimits": { "ExemptNetworks": [ "10.0.1.0/24" ] } }   // the front end's servers (appsettings.Production.json)
//
// or a read token for the front end (aronia op tokens.create kind=read name=web site=main), so it counts as itself. Kestrel on a
//#endif
// Unix socket has no client address: every request there counts as one network unless a known proxy names the client.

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
