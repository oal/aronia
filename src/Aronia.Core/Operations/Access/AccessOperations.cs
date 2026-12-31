using System.Text.Json;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Users;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Operations.Access;

[Operation("access.mine", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "What you may do here, as the executor's policy resolves it (grants ∩ scopes): your scopes and permissions, per site and content type (what you may do with every entry of the type there, and what grant limits let you do only under a subtree, in some locales or with your own entries, and where you may make a new one, as the shared drafts or a changeset have the pages), whether the environment's policy lets you publish directly or needs a person's approval of a changeset, whether you may approve, the operations you may run at all (an input can need more, such as a field's permission), and your preferences. A convenience for hiding what would be refused: every call is still checked.")]
[HttpEndpoint("GET", "access")]
[OperationExample("What I may do", "{}")]
[OperationReasons(NotFoundReason.Changeset)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetMyAccess : IOperation<AccessView>
{
    /// <summary>
    /// The changeset you work in: where you may make a new entry (<c>create</c>) goes by its pages and site settings; the shared drafts' when left out.
    /// </summary>
    public Guid? Changeset { get; init; }
}

/// <summary>
/// What an actor may do (<c>access.mine</c>, docs/spec/13-admin.md#permissions-in-the-admin). <see cref="Permissions"/>
/// lists concrete permissions (the built-in ones and the model's field permissions), never <c>*</c>.
/// <see cref="PublishDirectly"/> is whether a change to published content without a changeset is allowed at all (the
/// executor's policy for <c>entries.publish</c>, and the environment's approval policy without type or site rules);
/// <see cref="PublishApproval"/> says why not when the approval policy is the reason. Per type, the same with the
/// type's and site's approval rules.
/// </summary>
public sealed record AccessView(
    AccessActor Actor,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<string> Permissions,
    bool PublishDirectly,
    string? PublishApproval,
    bool Approve,
    IReadOnlyList<SiteAccess> Sites,
    IReadOnlyList<string> Operations,
    UserPreferences? Preferences)
{
    /// <summary>
    /// The content types whose entries may belong to no site (<see cref="ContentTypeSchema.MayBelongToNoSite"/>: not pages,
    /// singletons, redirects or types limited to some sites with <c>[AllowedIn]</c>, as <c>entries.create</c> decides) and
    /// what the actor may do with such entries: the approval policy's rules without a site.
    /// </summary>
    public IReadOnlyList<TypeAccess> Unsited { get; init; } = [];

    /// <summary>
    /// The roles the person has through identity providers, and until when they count for connections, personal tokens, work
    /// that runs later and sessions started another way (docs/spec/09-security.md#mapped-roles-and-connections); left out when there are none, or no
    /// limit. Roles that give nothing the person's other roles don't are left out too.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProviderRoles>? ProviderRoles { get; init; }

    /// <summary>
    /// The identity providers whose roles don't count for the actor asking, here and now, until the person signs in through them
    /// again; left out when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProviderSignIn>? SignInAgain { get; init; }
}

/// <summary>
/// An identity provider, as people see it called, whose roles don't count until the person signs in through it again;
/// <paramref name="Removed"/> when it can't give those roles here any more (it isn't configured, or maps no group to them), so they can't.
/// </summary>
public sealed record ProviderSignIn(string Provider, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Removed);

/// <summary>
/// Roles mapped from an identity provider's groups (<paramref name="Provider"/>, as people see it called), confirmed at the
/// person's last sign-in through it; after <paramref name="CountsUntil"/> they count only once they sign in there again, except in a session such a
/// sign-in started. <see cref="Removed"/>: the provider can't give them here any more, so nobody can.
/// </summary>
public sealed record ProviderRoles(string Provider, IReadOnlyList<string> Roles, DateTimeOffset ConfirmedAt, DateTimeOffset CountsUntil, bool Lapsed)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Removed { get; init; }
}

/// <summary>Who is asking: the actor's kind, id, name and client, and whether the client is an agent.</summary>
public sealed record AccessActor(ActorKind Kind, string Id, string? Name, string? Client, bool Agent);

/// <summary>A site's content types (those whose entries may belong to it) and what the actor may do with each.</summary>
public sealed record SiteAccess(string Site, IReadOnlyList<TypeAccess> Types);

/// <summary>
/// What the actor may do with a content type's entries in a site: its content permissions for every entry of the type there,
/// whether it may publish them directly (and why not, when the approval policy is the reason), and the fields whose
/// permission it lacks. <see cref="Limited"/> adds what grant limits allow only for some of them.
/// </summary>
public sealed record TypeAccess(string Type, IReadOnlyList<string> Permissions, bool PublishDirectly, string? PublishApproval, IReadOnlyList<string> ReadOnlyFields)
{
    /// <summary>
    /// The content permissions a limited grant gives only under a subtree, in some locales or for the actor's own entries
    /// (docs/spec/09-security.md#grant-limits-m21), one item per such grant; empty without limits.
    /// </summary>
    public IReadOnlyList<LimitedAccess> Limited { get; init; } = [];

    /// <summary>
    /// Where the actor may make a new entry of the type here, by its limits: anywhere, or only under some pages. Left out for an actor
    /// without limited grants, who may wherever it may run <c>entries.create</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CreatePlace? Create { get; init; }
}

/// <summary>
/// Permissions a grant gives for some of a type's entries: under the page <see cref="Subtree"/> (its descendants and what is
/// anchored under them), in <see cref="Locales"/>, and only the actor's own (<see cref="OwnOnly"/>); null for no such limit.
/// </summary>
public sealed record LimitedAccess(IReadOnlyList<string> Permissions, Guid? Subtree, IReadOnlyList<string>? Locales, bool OwnOnly);

internal sealed class GetMyAccessHandler(IOperationPolicy policy, OperationCatalog catalog) : IOperationHandler<GetMyAccess, AccessView>
{
    /// <summary>The permissions that apply to a content type's entries.</summary>
    private static readonly string[] ContentPermissions =
        [Permissions.ContentRead, Permissions.ContentWrite, Permissions.ContentPublish, Permissions.ContentDelete, Permissions.ContentVisibility, Permissions.ChangesetsApprove];

    /// <summary>
    /// What the actor may do with a type's entries in a site (null: entries of no site): the permissions a grant gives for
    /// every such entry, and those a grant with a subtree, locale or own-entries limit gives for some of them.
    /// </summary>
    private static TypeAccess Of(Actor actor, ContentTypeSchema type, string? site, bool publishDirectly, string? why)
    {
        if (actor.Grants is not { } grants)
        {
            return new TypeAccess(type.Key, [.. ContentPermissions.Where(actor.HasPermission)], publishDirectly, why,
                [.. type.Fields.Where(f => f.MissingPermission(actor) is not null).Select(f => f.Key)]);
        }
        var reaching = grants.Where(g => (g.Limits.Site is null || g.Limits.Site == site) && (g.Limits.Types is null || g.Limits.Types.Contains(type.Key, StringComparer.Ordinal))).ToList();
        var whole = reaching.Where(g => g.Limits.Subtree is null && g.Limits.Locales is null && !g.Limits.OwnOnly).ToList();
        var everywhere = ContentPermissions.Where(p => whole.Any(g => g.Allows(p))).ToList();
        var limited = reaching.Except(whole)
            .Select(g => new LimitedAccess([.. ContentPermissions.Where(p => g.Allows(p) && !everywhere.Contains(p))], g.Limits.Subtree, g.Limits.Locales, g.Limits.OwnOnly))
            .Where(l => l.Permissions.Count > 0)
            .ToList();
        return new TypeAccess(type.Key, everywhere, publishDirectly && everywhere.Contains(Permissions.ContentPublish), why,
            [.. type.Fields.Where(f => f.RequiredPermissions.Any(p => !reaching.Any(g => g.Allows(p)))).Select(f => f.Key)])
        {
            Limited = limited,
        };
    }

    public async ValueTask<AccessView> Handle(GetMyAccess op, OperationContext ctx, CancellationToken ct)
    {
        var actor = ctx.Actor;
        var schema = ctx.Schema;
        Guid? layer = op.Changeset is { } changeset ? (await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false)).Id : null;
        var fieldPermissions = schema.Types.SelectMany(t => t.DocumentFields).SelectMany(f => f.RequiredPermissions).Distinct(StringComparer.Ordinal);
        var permissions = Permissions.BuiltIn.Concat(fieldPermissions.Order(StringComparer.Ordinal)).Where(actor.HasPermission).Distinct(StringComparer.Ordinal).ToList();

        // The operations the actor may run at all: the executor's own policy, asked without an input.
        var allowed = new List<string>();
        foreach (var operation in catalog.Operations)
        {
            if (OperationExecutor.AgentRefusal(actor, operation) is null &&
                await policy.AuthorizeAsync(actor, operation, IOperationPolicy.NoInput, ct).ConfigureAwait(false) is null)
            {
                allowed.Add(operation.Name);
            }
        }
        allowed.Sort(StringComparer.Ordinal);
        var mayPublish = catalog.Find("entries.publish") is { } publish && allowed.Contains(publish.Name);
        var approval = ctx.Approvals.Requires(new ApprovalSubject(actor, [], [], false));

        var sites = new List<SiteAccess>();
        var reads = new ChainReads(ctx);
        foreach (var site in ctx.Registry.ServedSites)
        {
            var types = new List<TypeAccess>();
            if (!actor.ReadsSite(site.Id))
            {
                continue;
            }
            foreach (var type in schema.Types.Where(t => t.CanBeEntry && !t.Retired && t.AllowedIn(site.Id)))
            {
                var why = ctx.Approvals.Requires(new ApprovalSubject(actor, [type.Key], [site.Id], false));
                types.Add(Of(actor, type, site.Id, mayPublish && why is null, why) with
                {
                    Create = await EntryLimits.CreatePlaceAsync(ctx, type, site.Id, layer, reads, ct).ConfigureAwait(false),
                });
            }
            sites.Add(new SiteAccess(site.Id, types));
        }

        var unsited = new List<TypeAccess>();
        foreach (var type in schema.Types.Where(t => t.CanBeEntry && !t.Retired && t.MayBelongToNoSite))
        {
            var why = ctx.Approvals.Requires(new ApprovalSubject(actor, [type.Key], [null], false));
            unsited.Add(Of(actor, type, null, mayPublish && why is null, why) with
            {
                Create = await EntryLimits.CreatePlaceAsync(ctx, type, null, layer, reads, ct).ConfigureAwait(false),
            });
        }

        UserPreferences? preferences = null;
        IReadOnlyList<ProviderRoles> providerRoles = [];
        // A site limit narrows reading too: permissions only where a grant reaches.
        permissions = actor.Grants is null ? permissions : [.. permissions.Where(p => !ContentPermissions.Contains(p) || sites.Any(s => s.Types.Any(t => t.Permissions.Contains(p) || t.Limited.Any(l => l.Permissions.Contains(p))))
            || unsited.Any(t => t.Permissions.Contains(p) || t.Limited.Any(l => l.Permissions.Contains(p))))];
        if (actor.Kind == ActorKind.User && await ctx.Session.Identity.GetUserAsync(actor.Id, ct).ConfigureAwait(false) is { } user)
        {
            preferences = new UserPreferences(user.Language);
            var stored = await ctx.Session.Identity.GetGrantsAsync(actor.Id, ct).ConfigureAwait(false);
            // What the person has without a provider, or what counts now, may give the same: then there is nothing to say of a role.
            var lasting = AccessGrants.Of(ctx.Access, actor.Id, user, [.. stored.Where(g => AccessGrants.Provider(g) is null)], ctx.Now).Grants;
            var counting = AccessGrants.Of(ctx.Access, actor.Id, user, stored, ctx.Now).Grants;
            providerRoles = [.. stored
                .Select(g => (Grant: g, Until: AccessGrants.CountsUntil(ctx.Access, g)))
                .Where(g => g.Until is { } until && !AccessGrants.Covers(ctx.Access, until <= ctx.Now ? counting : lasting, g.Grant))
                .GroupBy(g => (Provider: AccessGrants.Provider(g.Grant)!, Removed: !ctx.Access.GivesRole(AccessGrants.Provider(g.Grant)!, g.Grant.Role)))
                .OrderBy(g => g.Key.Provider, StringComparer.Ordinal).ThenBy(g => g.Key.Removed)
                .Select(g => new ProviderRoles(ctx.Access.ProviderLabel(g.Key.Provider), [.. g.Select(r => r.Grant.Role).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                    g.Min(r => r.Grant.ConfirmedAt ?? r.Grant.CreatedAt), g.Min(r => r.Until!.Value), g.Min(r => r.Until!.Value) <= ctx.Now) { Removed = g.Key.Removed })];
        }
        return new AccessView(new AccessActor(actor.Kind, actor.Id, actor.Name, actor.Client, actor.Agent), [.. actor.Scopes], permissions,
            mayPublish && approval is null, approval, await ChangesetReviews.MayApproveAsync(actor, policy, catalog, ct).ConfigureAwait(false), sites, allowed, preferences)
        {
            Unsited = unsited,
            ProviderRoles = providerRoles.Count > 0 ? providerRoles : null,
            SignInAgain = actor.Lapsed.Count > 0 ? [.. actor.Lapsed.Select(l => new ProviderSignIn(l.Provider, l.Removed))] : null,
        };
    }
}

[Operation("sites.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List the sites this host serves (with a grant limited to some sites, only those: limited is then true): each one's id, locales (the first is the default), URL strategy, and where it is public in this environment: its origin, its aliases and whether it may be indexed (Aronia:Sites:{site}:Origin, :Aliases, :Indexable), and each locale's origin and aliases (its own with a host per locale, Aronia:Sites:{site}:Locales:{locale}); its label (and translations) from the model, and where it is previewed: a template with {token} (Aronia:Sites:{site}:PreviewUrl, else its origin's /__aronia/preview?path=/#token={token}), per locale too.")]
[HttpEndpoint("GET", "sites")]
[OperationExample("Every site", "{}")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListSites : IOperation<SiteList>;

/// <summary>The sites this host serves that the actor's grants reach.</summary>
public sealed record SiteList(IReadOnlyList<SiteView> Items)
{
    /// <summary>Whether the host serves sites the actor's grants don't reach, which are left out; left out itself when it doesn't.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Limited { get; init; }
}

/// <summary>
/// A served site: its locales (the default first), how its URLs carry the locale, and, from this environment's
/// configuration, its origin (null when none is configured; with a host per locale, the default locale's), the aliases
/// that redirect to it, whether search engines may index it, each locale's origin (<see cref="Origins"/>: with a host per
/// locale its own, a locale without one left out; otherwise the site's) and, with a host per locale, each locale's
/// aliases (<see cref="LocaleAliases"/>, empty otherwise).
/// </summary>
public sealed record SiteView(string Id, IReadOnlyList<string> Locales, string DefaultLocale, string UrlStrategy, string? Origin, IReadOnlyList<string> Aliases, bool Indexable,
    IReadOnlyDictionary<string, string> Origins, IReadOnlyDictionary<string, IReadOnlyList<string>> LocaleAliases)
{
    /// <summary>The site's name for people (<c>[Display]</c> on its class), or null when the model gives none: show the id then.</summary>
    public string? Label { get; init; }

    /// <summary>The label's translations by language (<c>Labels.{language}.resx</c>, key <c>site:{id}</c>).</summary>
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Where the site is previewed, with <c>{token}</c> where a preview token goes (<c>Aronia:Sites:{site}:PreviewUrl</c>, else its
    /// origin with <c>/__aronia/preview?path=/#token={token}</c>; with a host per locale the default locale's). The standard route
    /// alone (a relative URL) for a site the host renders on the CMS's own address; null when the site has no preview here.
    /// </summary>
    public string? Preview { get; init; }

    /// <summary>Each locale's preview template (beside <see cref="Origins"/>; a locale without a preview is left out).</summary>
    public IReadOnlyDictionary<string, string> Previews { get; init; } = new Dictionary<string, string>();
}

internal sealed class ListSitesHandler(SchemaRegistry registry, IUrlSites? hosts = null) : IOperationHandler<ListSites, SiteList>
{
    public ValueTask<SiteList> Handle(ListSites op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(new SiteList([..
        registry.ServedSites.Where(s => ctx.Actor.SeesSite(s.Id)).Select(s =>
        {
            var address = hosts?.AddressOf(s.Id) ?? new SiteAddress(null, [], false);
            return new SiteView(s.Id, s.Locales, s.DefaultLocale, JsonNamingPolicy.CamelCase.ConvertName(s.UrlStrategy.ToString()), address.Origin, address.Aliases, address.Indexable,
                address.Origins(s.Locales), address.Locales.ToDictionary(l => l.Key, l => l.Value.Aliases, StringComparer.Ordinal))
            {
                Label = ctx.Schema.Manifest.Sites.FirstOrDefault(m => m.Id == s.Id)?.Label,
                Labels = ctx.Schema.Manifest.SiteLabels(s.Id),
                Preview = address.Preview,
                Previews = address.Previews(s.Locales),
            };
        })])
    {
        Limited = registry.ServedSites.Any(s => !ctx.Actor.SeesSite(s.Id)),
    });
}
