using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Mcp;
using Aronia.Media.NetVips;
using Aronia.Postgres;
using AroniaStarter.Model;

// The Aronia host. `aspire run` (or `aronia dev`) starts it with Postgres, the seed and the front end. At startup the
// system schema migrates and the content model's schema plan applies. AddMcp() serves the remote MCP server at /mcp
// with its OAuth flow and sign-in page: in development on this machine the local developer signs in there; people sign
// in with passkeys (invite them with aronia users invite; email goes out through Aronia:Email:Smtp) or through
// identity providers (Aronia:Identity:Oidc or Aronia:Identity:Providers, or WithOidc in the AppHost). Outside
// development set the host's public URL (Aronia:Identity:Issuer; the host doesn't start without it). AddAdmin() serves
// the review and approval UI at /admin: the approval links the CLI and MCP give open there.

var builder = WebApplication.CreateBuilder(args);

builder.AddAronia(cms => cms
    .UsePostgres(builder.Configuration.GetConnectionString("aronia")
        ?? throw new InvalidOperationException("Set ConnectionStrings:aronia."))
    .AddContentModel<StarterModel>()
    .AddSite<MainSite>()
    // Uploads on the local disk. For S3 (or MinIO) or Azure Blob, add the Aronia.Blobs.S3 or Aronia.Blobs.Azure package
    // and use .UseS3Blobs() or .UseAzureBlobs() here, configured under Aronia:Blobs:S3 or Aronia:Blobs:Azure.
    .UseFileSystemBlobs(builder.Configuration["Blobs:Root"] ?? Path.Combine(builder.Environment.ContentRootPath, "data", "blobs"))
    .UseNetVips()
    .AddMcp()
    .AddAdmin());

// Behind a reverse proxy or load balancer, the per-IP throttles (recovery requests, password attempts) and the rate
// limits need the client's address, not the proxy's. Name your proxies, and only they may set it (X-Forwarded-For and
// -Proto), in appsettings.Production.json or the environment:
//
//   "Aronia": { "ForwardedHeaders": { "KnownProxies": [ "10.0.0.10" ], "KnownNetworks": [ "10.0.2.0/24" ] } }
//   Aronia__ForwardedHeaders__KnownProxies__0=10.0.0.10
//
// Outside development the rate limits are on and count anonymous requests per address, loopback included (a proxy on
// the same machine would otherwise switch them off for everyone), so the front end's server-side rendering, which reads anonymously from a few addresses, needs one of:
//
//   "Aronia": { "RateLimits": { "ExemptNetworks": [ "10.0.1.0/24" ] } }   // the front end's servers (appsettings.Production.json)
//
// or a read token for the front end (aronia op tokens.create kind=read name=web site=main), so it counts as itself. Kestrel on a
// Unix socket has no client address: every request there counts as one network unless a known proxy names the client.

var app = builder.Build();
app.MapAronia();
app.Run();
