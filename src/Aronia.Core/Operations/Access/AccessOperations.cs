using System.Text.Json;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Operations.Users;
using Aronia.Schema;

namespace Aronia.Operations.Access;

[Operation("access.mine", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "What you may do here, as the executor's policy resolves it (grants ∩ scopes): your scopes and permissions, per site and content type (the same everywhere today; grant limits fit in here when they come), whether the environment's policy lets you publish directly or needs a person's approval of a changeset, whether you may approve, the operations you may run at all (an input can need more, such as a field's permission), and your preferences. A convenience for hiding what would be refused: every call is still checked.")]
[HttpEndpoint("GET", "access")]
[OperationExample("What I may do", "{}")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetMyAccess : IOperation<AccessView>;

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
    /// The content types whose entries may belong to no site (every type but pages) and what the actor may do with such
    /// entries: the approval policy's rules without a site.
    /// </summary>
    public IReadOnlyList<TypeAccess> Unsited { get; init; } = [];
}

/// <summary>Who is asking: the actor's kind, id, name and client, and whether the client is an agent.</summary>
public sealed record AccessActor(ActorKind Kind, string Id, string? Name, string? Client, bool Agent);

/// <summary>A site's content types (those whose entries may belong to it) and what the actor may do with each.</summary>
public sealed record SiteAccess(string Site, IReadOnlyList<TypeAccess> Types);

/// <summary>
/// What the actor may do with a content type's entries in a site: its content permissions, whether it may publish them
/// directly (and why not, when the approval policy is the reason), and the fields whose permission it lacks.
/// </summary>
public sealed record TypeAccess(string Type, IReadOnlyList<string> Permissions, bool PublishDirectly, string? PublishApproval, IReadOnlyList<string> ReadOnlyFields);

internal sealed class GetMyAccessHandler(IOperationPolicy policy, OperationCatalog catalog) : IOperationHandler<GetMyAccess, AccessView>
{
    /// <summary>The permissions that apply to a content type's entries.</summary>
    private static readonly string[] ContentPermissions =
        [Permissions.ContentRead, Permissions.ContentWrite, Permissions.ContentPublish, Permissions.ContentDelete, Permissions.ContentVisibility, Permissions.ChangesetsApprove];

    public async ValueTask<AccessView> Handle(GetMyAccess op, OperationContext ctx, CancellationToken ct)
    {
        var actor = ctx.Actor;
        var schema = ctx.Schema;
        var fieldPermissions = schema.Types.SelectMany(t => t.Fields).Select(f => f.Manifest.RequiresPermission).OfType<string>().Distinct(StringComparer.Ordinal);
        var permissions = Permissions.BuiltIn.Concat(fieldPermissions.Order(StringComparer.Ordinal)).Where(actor.HasPermission).Distinct(StringComparer.Ordinal).ToList();

        // The operations the actor may run at all: the executor's own policy, asked without an input.
        var allowed = new List<string>();
        foreach (var operation in catalog.Operations)
        {
            if (await policy.AuthorizeAsync(actor, operation, IOperationPolicy.NoInput, ct).ConfigureAwait(false) is null)
            {
                allowed.Add(operation.Name);
            }
        }
        allowed.Sort(StringComparer.Ordinal);
        var mayPublish = catalog.Find("entries.publish") is { } publish && allowed.Contains(publish.Name);
        var approval = ctx.Approvals.Requires(new ApprovalSubject(actor, [], [], false));

        var sites = new List<SiteAccess>();
        foreach (var site in ctx.Registry.ServedSites)
        {
            var types = new List<TypeAccess>();
            foreach (var type in schema.Types.Where(t => t.CanBeEntry && !t.Retired && (t.AllowedSites is null || t.AllowedSites.Contains(site.Id))))
            {
                var why = ctx.Approvals.Requires(new ApprovalSubject(actor, [type.Key], [site.Id], false));
                types.Add(new TypeAccess(type.Key, [.. ContentPermissions.Where(actor.HasPermission)], mayPublish && why is null, why,
                    [.. type.Fields.Where(f => f.Manifest.RequiresPermission is { } p && !actor.HasPermission(p)).Select(f => f.Key)]));
            }
            sites.Add(new SiteAccess(site.Id, types));
        }

        var unsited = new List<TypeAccess>();
        foreach (var type in schema.Types.Where(t => t.CanBeEntry && !t.Retired && !t.IsPage))
        {
            var why = ctx.Approvals.Requires(new ApprovalSubject(actor, [type.Key], [null], false));
            unsited.Add(new TypeAccess(type.Key, [.. ContentPermissions.Where(actor.HasPermission)], mayPublish && why is null, why,
                [.. type.Fields.Where(f => f.Manifest.RequiresPermission is { } p && !actor.HasPermission(p)).Select(f => f.Key)]));
        }

        UserPreferences? preferences = null;
        if (actor.Kind == ActorKind.User && await ctx.Session.Identity.GetUserAsync(actor.Id, ct).ConfigureAwait(false) is { } user)
        {
            preferences = new UserPreferences(user.Language);
        }
        return new AccessView(new AccessActor(actor.Kind, actor.Id, actor.Name, actor.Client, actor.Agent), [.. actor.Scopes], permissions,
            mayPublish && approval is null, approval, await ChangesetReviews.MayApproveAsync(actor, policy, catalog, ct).ConfigureAwait(false), sites, allowed, preferences)
        {
            Unsited = unsited,
        };
    }
}

[Operation("sites.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List the sites this host serves: each one's id, locales (the first is the default), URL strategy, and where it is public in this environment: its origin, its aliases and whether it may be indexed (Aronia:Sites:{site}:Origin, :Aliases, :Indexable), and each locale's origin and aliases (its own with a host per locale, Aronia:Sites:{site}:Locales:{locale}).")]
[HttpEndpoint("GET", "sites")]
[OperationExample("Every site", "{}")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListSites : IOperation<SiteList>;

public sealed record SiteList(IReadOnlyList<SiteView> Items);

/// <summary>
/// A served site: its locales (the default first), how its URLs carry the locale, and, from this environment's
/// configuration, its origin (null when none is configured; with a host per locale, the default locale's), the aliases
/// that redirect to it, whether search engines may index it, each locale's origin (<see cref="Origins"/>: with a host per
/// locale its own, a locale without one left out; otherwise the site's) and, with a host per locale, each locale's
/// aliases (<see cref="LocaleAliases"/>, empty otherwise).
/// </summary>
public sealed record SiteView(string Id, IReadOnlyList<string> Locales, string DefaultLocale, string UrlStrategy, string? Origin, IReadOnlyList<string> Aliases, bool Indexable,
    IReadOnlyDictionary<string, string> Origins, IReadOnlyDictionary<string, IReadOnlyList<string>> LocaleAliases);

internal sealed class ListSitesHandler(SchemaRegistry registry, IUrlSites? hosts = null) : IOperationHandler<ListSites, SiteList>
{
    public ValueTask<SiteList> Handle(ListSites op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(new SiteList([..
        registry.ServedSites.Select(s =>
        {
            var address = hosts?.AddressOf(s.Id) ?? new SiteAddress(null, [], false);
            return new SiteView(s.Id, s.Locales, s.DefaultLocale, JsonNamingPolicy.CamelCase.ConvertName(s.UrlStrategy.ToString()), address.Origin, address.Aliases, address.Indexable,
                address.Origins(s.Locales), address.Locales.ToDictionary(l => l.Key, l => l.Value.Aliases, StringComparer.Ordinal));
        })]));
}
