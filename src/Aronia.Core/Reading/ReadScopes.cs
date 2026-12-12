using Aronia.Media;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Reading;

/// <summary>What to read, and for whom: what makes a request's <see cref="ReadScope"/> in process.</summary>
public sealed record ReadRequest
{
    /// <summary>The site's id. Optional when the host serves one site.</summary>
    public string? Site { get; init; }

    /// <summary>
    /// The locale to read in; null for a resolved path's own, else the site's default. Needed to resolve a path on a site
    /// where each locale has its own host.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>
    /// The visibility groups of a signed-in visitor (empty for one in no group: they see what is for anyone signed in);
    /// null for a visitor who isn't. The caller has checked who they are: these are trusted as given.
    /// </summary>
    public IReadOnlyCollection<string>? VisitorGroups { get; init; }

    /// <summary>A preview token (<c>arp_…</c>): the read shows its stack, every visibility. It is checked, and wins over <see cref="VisitorGroups"/>.</summary>
    public string? PreviewToken { get; init; }

    /// <summary>Whether a preview's texts carry stega marks (for the admin's preview pane); nothing outside a preview.</summary>
    public bool Stega { get; init; }

    /// <summary>The asset URLs to give, where a front end serves assets at addresses of its own; null for the host's.</summary>
    public IAssetUrls? AssetUrls { get; init; }
}

/// <summary>
/// Makes the scope a request reads in: its site, who reads, and from which source. The Query API's endpoints and reads in
/// process share it, so a token or a visitor's groups mean the same everywhere.
/// </summary>
public sealed class ReadScopes(SchemaRegistry registry, QueryOptions options, TokenAuthenticator tokens, PreviewOptions? preview = null, IAssetUrls? assets = null, AssetServer? server = null)
{
    /// <summary>A site this host serves: the one named, or the only one.</summary>
    public SiteDefinition Site(string? id)
    {
        if (id is null)
        {
            if (registry.ServedSites.Count != 1)
            {
                throw Fail.Usage(UsageReason.BadInput, "Name the site (?site=…): this host serves more than one.",
                    $"Sites: {string.Join(", ", registry.ServedSites.Select(s => s.Id))}.", [new ProblemError("/site", "badInput", "missing")]);
            }
            return registry.ServedSites[0];
        }
        return registry.FindServedSite(id)
            ?? throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{id}'.", $"The sites are: {string.Join(", ", registry.ServedSites.Select(s => s.Id))}.");
    }

    /// <summary>The scope of a read in process. The code that asks is trusted with the visitor's groups; a preview token is checked as the Query API checks it.</summary>
    public async ValueTask<ReadScope> CreateAsync(ReadRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var site = Site(request.Site);
        if (request.PreviewToken is { Length: > 0 } token)
        {
            var row = TokenAuthenticator.IsAroniaToken(token) ? await tokens.AuthenticateQueryTokenAsync(token, cancellationToken).ConfigureAwait(false) : null;
            if (row?.Kind != TokenKinds.Preview)
            {
                throw Fail.Unauthenticated(UnauthenticatedReason.InvalidToken, "The token isn't a preview token.", "Create a preview link (preview.createToken, aronia cs preview).");
            }
            return await CreateAsync(site, AccessOf(row, site.Id), request.Stega, cancellationToken, request.AssetUrls).ConfigureAwait(false);
        }
        var access = request.VisitorGroups is { } groups
            ? new QueryAccess(Reader.WithGroups(groups), ReadSource.Published, Personal: true)
            // A private site's pages are never stored by shared caches, whoever reads them.
            : new QueryAccess(Reader.Anonymous, ReadSource.Published, Personal: options.PrivateSites.Contains(site.Id, StringComparer.Ordinal));
        return await CreateAsync(site, access, stega: false, cancellationToken, request.AssetUrls).ConfigureAwait(false);
    }

    /// <summary>The scope of what <paramref name="access"/> allows on a site. A preview's asset URLs are bound to its token, so assets that aren't published show.</summary>
    public async ValueTask<ReadScope> CreateAsync(SiteDefinition site, QueryAccess access, bool stega, CancellationToken cancellationToken, IAssetUrls? urls = null)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!registry.CanRead)
        {
            throw Fail.Unavailable(UnavailableReason.SchemaPending, "This host serves the site alone, and waits for the host that manages the database to start with this version.",
                "Start the host with the CMS (Aronia:Roles web,worker) on the same database first.");
        }
        var bound = urls;
        if (access.PreviewToken is { } grant && (urls ?? assets) is { } own && server is not null)
        {
            var key = PreviewAssets.DeriveKey(await server.SigningKeyAsync(cancellationToken).ConfigureAwait(false));
            bound = new PreviewAssetUrls(own, key, grant);
        }
        return new ReadScope(access.Source, site, access.Reader) { Personal = access.Personal, AssetUrls = bound, Stega = stega && preview?.Stega != false };
    }

    /// <summary>
    /// What a read token or preview token allows on a site: the site's public and signed-in entries and the groups a read
    /// token unlocks, or a preview token's stack (the shared drafts if it names them, then its changesets in order) over
    /// published content, every visibility. A token for another site is refused.
    /// </summary>
    public static QueryAccess AccessOf(TokenRow token, string siteId)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.SiteId != siteId)
        {
            throw Fail.Refused(RefusedReason.MissingPermission, $"The {token.Kind} token is for the site '{token.SiteId}', not '{siteId}'.", $"Use a {token.Kind} token for this site.");
        }
        if (token.Kind == TokenKinds.Preview)
        {
            var layers = new List<Guid>();
            if ((bool?)token.Details["shared"] == true)
            {
                layers.Add(StackSource.SharedLayer);
            }
            layers.AddRange(token.Details["changesets"]?.AsArray().Select(c => Guid.TryParse((string?)c, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty) ?? []);
            return new QueryAccess(Reader.Preview, new StackSource(layers), Personal: true)
            {
                PreviewToken = token.ExpiresAt is { } expires ? new PreviewTokenGrant(token.Id, expires) : null,
            };
        }
        var groups = token.Details["groups"]?.AsArray().Select(g => (string?)g).OfType<string>() ?? [];
        return new QueryAccess(Reader.WithGroups(groups), ReadSource.Published, Personal: true);
    }
}
