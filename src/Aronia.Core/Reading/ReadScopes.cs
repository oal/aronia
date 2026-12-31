using System.Text.Json.Nodes;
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

    /// <summary>Whether a preview's documents carry <c>sys.hints</c> (for the admin's preview pane); nothing outside a preview.</summary>
    public bool Hints { get; init; }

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
            return await CreateAsync(site, AccessOf(row, site.Id), request.Stega, cancellationToken, request.AssetUrls, request.Hints).ConfigureAwait(false);
        }
        if (request.VisitorGroups is { } visitorGroups)
        {
            CheckDeclared(visitorGroups);
        }
        var access = request.VisitorGroups is { } groups
            ? new QueryAccess(Reader.WithGroups(groups), ReadSource.Published, Personal: true)
            // A private site's pages are never stored by shared caches, whoever reads them.
            : new QueryAccess(Reader.Anonymous, ReadSource.Published, Personal: options.PrivateSites.Contains(site.Id, StringComparer.Ordinal));
        return await CreateAsync(site, access, stega: false, cancellationToken, request.AssetUrls, hints: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Visitor groups given in process must be groups the model declares (docs/spec/04-schema.md#visibility-groups-m20), once
    /// it declares any: a group nothing can name is a typo that would quietly read as a visitor in no group.
    /// </summary>
    private void CheckDeclared(IEnumerable<string> groups)
    {
        var listed = groups.ToList();
        var invalid = listed.Where(g => g != Reader.SignedInVisibility && !VisibilityGroupNames.IsName(g)).ToList();
        if (invalid.Count > 0)
        {
            throw Fail.Usage(UsageReason.BadInput, $"The visitor's groups name {(invalid.Count == 1 ? "a group" : "groups")} that can't be one: {string.Join(", ", invalid.Select(g => $"'{g}'"))}. A group's name is {VisibilityGroupNames.Rule}.",
                "Leave out names that aren't groups, or declare the group with [assembly: VisibilityGroup].",
                [new ProblemError("/visitorGroups", "badInput", string.Join(", ", invalid))]);
        }
        var declared = registry.Schema.VisibilityGroups;
        if (declared.Count == 0)
        {
            return;
        }
        var unknown = listed.Where(g => g != Reader.SignedInVisibility && !declared.Contains(g)).ToList();
        if (unknown.Count > 0)
        {
            throw Fail.Usage(UsageReason.BadInput, $"The visitor's groups name {(unknown.Count == 1 ? "a group" : "groups")} the model doesn't declare: {string.Join(", ", unknown)}.",
                $"Declare them with [assembly: VisibilityGroup(\"…\")], or leave them out. The model's groups: {string.Join(", ", declared.Order(StringComparer.Ordinal))}.");
        }
    }

    /// <summary>The scope of what <paramref name="access"/> allows on a site. A preview's asset URLs are bound to its token, so assets that aren't published show.</summary>
    public async ValueTask<ReadScope> CreateAsync(SiteDefinition site, QueryAccess access, bool stega, CancellationToken cancellationToken, IAssetUrls? urls = null, bool hints = false)
    {
        ArgumentNullException.ThrowIfNull(access);
        var view = registry.View;
        view.EnsureReadable();
        var bound = urls;
        RestrictedAssetSigner? restricted = null;
        if (access.PreviewToken is { } grant && (urls ?? assets) is { } own && server is not null)
        {
            var key = PreviewAssets.DeriveKey(await server.SigningKeyAsync(cancellationToken).ConfigureAwait(false));
            bound = new PreviewAssetUrls(own, key, grant);
        }
        else if (server is not null && !access.Reader.Visibility.SetEquals([Reader.PublicVisibility]))
        {
            // A reader who sees more than public content gets signed URLs for the restricted assets it sees (M20-C).
            restricted = await server.RestrictedSignerAsync(cancellationToken).ConfigureAwait(false);
        }
        return new ReadScope(access.Source, site, access.Reader)
        {
            View = view, Preview = access.Preview, Personal = access.Personal, AssetUrls = bound, RestrictedAssets = restricted, Stega = stega && preview?.Stega != false,
            Hints = hints, PreviewLanguage = access.PreviewLanguage,
        };
    }

    /// <summary>
    /// What a read token or preview token allows on a site: the site's public and signed-in entries and the groups a read
    /// token unlocks, or a preview token's stack (the shared drafts if it names them, then its changesets in order) over
    /// published content, or what is published only (<c>published: true</c>), every visibility. A token for another site is refused.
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
            var grant = token.ExpiresAt is { } expires ? new PreviewTokenGrant(token.Id, expires) : null;
            var language = token.Details["language"] is JsonValue chosen && chosen.TryGetValue<string>(out var tag) && Operations.Users.UiLanguages.All.Contains(tag) ? tag : null;
            if ((bool?)token.Details["published"] == true)
            {
                // What is published now, read as a preview (M24): the published source itself, not a stack with no layers,
                // which reads the same but costs a stack's statement.
                return new QueryAccess(Reader.Preview, ReadSource.Published, Personal: true) { Preview = true, PreviewToken = grant, PreviewLanguage = language };
            }
            if (token.Details["versions"] is JsonObject versions)
            {
                // A published changeset's version overlay (M24-B, ADR 0037): no layers, the stored overlay the token was made with.
                var pin = new VersionPin(Guid.Parse((string)versions["changeset"]!), (string)versions["side"]!, Guid.Parse((string)versions["overlay"]!),
                    (string)versions["schemaHash"]!);
                return new QueryAccess(Reader.Preview, new StackSource([]) { Versions = pin }, Personal: true) { Preview = true, PreviewToken = grant, PreviewLanguage = language };
            }
            var layers = new List<Guid>();
            if ((bool?)token.Details["shared"] == true)
            {
                layers.Add(StackSource.SharedLayer);
            }
            layers.AddRange(token.Details["changesets"]?.AsArray().Select(c => Guid.TryParse((string?)c, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty) ?? []);
            return new QueryAccess(Reader.Preview, new StackSource(layers), Personal: true) { Preview = true, PreviewToken = grant, PreviewLanguage = language };
        }
        var groups = token.Details["groups"]?.AsArray().Select(g => (string?)g).OfType<string>() ?? [];
        return new QueryAccess(Reader.WithGroups(groups), ReadSource.Published, Personal: true);
    }

    /// <summary>The request header that narrows a read token's groups to a visitor's (docs/spec/06-api.md#query-api).</summary>
    public const string VisitorGroupsHeader = "Aronia-Visitor-Groups";

    /// <summary>
    /// The visitor's groups from <c>Aronia-Visitor-Groups</c>: null for <c>public</c> (a visitor who isn't signed in),
    /// otherwise the named groups with <c>signedIn</c> removed (an empty list is a signed-in visitor in no group, where
    /// an empty header can't be sent). Shared by the Query API and the forms submission endpoint.
    /// </summary>
    public static IReadOnlyList<string>? ParseVisitorGroups(string header)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (header.Trim() == Reader.PublicVisibility)
        {
            return null;
        }
        // signedIn (implied by any group) names a signed-in visitor in no group where an empty value can't be sent.
        var named = header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(g => g != Reader.SignedInVisibility).ToArray();
        if (named.Contains(Reader.PublicVisibility))
        {
            throw Fail.Usage(UsageReason.BadInput, $"{VisitorGroupsHeader} names public with groups: public alone is a visitor who isn't signed in.",
                "Send public alone, or the visitor's groups (signedIn for a visitor in none).",
                [new ProblemError("/headers/" + VisitorGroupsHeader, "badInput", header)]);
        }
        if (named.FirstOrDefault(g => !VisibilityGroupNames.IsName(g)) is { } invalidName)
        {
            throw Fail.Usage(UsageReason.BadInput, $"{VisitorGroupsHeader} names '{invalidName}', which isn't a visibility group's name ({VisibilityGroupNames.Rule}).",
                $"Send only the token's group names: name a group with {VisibilityGroupNames.Rule}.",
                [new ProblemError("/headers/" + VisitorGroupsHeader, "badInput", invalidName)]);
        }
        return named;
    }

    /// <summary>
    /// A read token's access narrowed to a visitor's groups (<c>Aronia-Visitor-Groups</c>; an empty value is a signed-in
    /// visitor in no group, as is <c>signedIn</c>, since some HTTP clients drop an empty header; <c>public</c> alone is a
    /// visitor who isn't signed in, who reads what a request without a token reads): each group must be one of the
    /// token's (<c>usage</c>/<c>badInput</c> otherwise), so the header only ever narrows. A preview token's access is left
    /// as it is (it sees everything).
    /// </summary>
    public static QueryAccess WithVisitorGroups(QueryAccess access, TokenRow token, string header)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(header);
        if (token.Kind == TokenKinds.Preview)
        {
            return access;
        }
        if (ParseVisitorGroups(header) is not { } named)
        {
            // A visitor who isn't signed in: the front end reads for them with its token, which a private site needs.
            return access with { Reader = Reader.Anonymous };
        }
        var held = token.Details["groups"]?.AsArray().Select(g => (string?)g).OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];
        var missing = named.Where(g => !held.Contains(g)).ToList();
        if (missing.Count > 0)
        {
            throw Fail.Usage(UsageReason.BadInput, $"{VisitorGroupsHeader} names {(missing.Count == 1 ? "a group" : "groups")} the read token doesn't hold: {string.Join(", ", missing)}.",
                $"Name only the token's groups ({(held.Count == 0 ? "it holds none" : string.Join(", ", held.Order(StringComparer.Ordinal)))}); the header narrows what the token reads, never widens it.",
                [new ProblemError("/headers/" + VisitorGroupsHeader, "badInput", string.Join(", ", missing))]);
        }
        return access with { Reader = Reader.WithGroups(named) };
    }
}
