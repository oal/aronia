using System.Text.Json.Serialization;

namespace Aronia.Operations.Access;

/// <summary>
/// What a grant's role is limited to (docs/spec/09-security.md#grant-limits-m21, ADR 0033): a site, a subtree of a site's
/// tree (a page, by id), content types, locales, and the holder's own entries. Every limit that is set applies (and);
/// a grant without limits gives its role everywhere. A <see cref="Site"/> limit narrows everything the grant gives,
/// reading included; the others narrow what it lets its holder change. A limited grant gives only the permissions that
/// apply to content (<see cref="Permissions.Limitable"/>): never one that administers the platform.
/// </summary>
public sealed record GrantLimits
{
    /// <summary>The site the grant applies in; null for every site.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Site { get; init; }

    /// <summary>
    /// The page whose subtree the grant changes: the page, its descendants, and the entries whose routes are anchored under
    /// one of them (a collection mounted there, a reference prefix taken from one of them), wherever the layer written puts
    /// them. Null for the whole site.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Subtree { get; init; }

    /// <summary>The content types whose entries the grant changes; null for every type.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Types { get; init; }

    /// <summary>
    /// The locales whose variants the grant changes; null for every locale (and the invariant part). With a locale limit,
    /// the invariant part (fields shared by every locale, and an entry's place) isn't covered.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Locales { get; init; }

    /// <summary>Whether the grant changes only entries its holder created.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OwnOnly { get; init; }

    /// <summary>No limits: the grant's role everywhere.</summary>
    public static GrantLimits None { get; } = new();

    /// <summary>Whether no limit is set.</summary>
    [JsonIgnore]
    public bool IsEmpty => Site is null && Subtree is null && Types is null && Locales is null && !OwnOnly;

    /// <summary>Whether only the site is limited: the grant then covers every entry of the site.</summary>
    [JsonIgnore]
    public bool SiteOnly => Subtree is null && Types is null && Locales is null && !OwnOnly;

    /// <summary>
    /// A stable text for the limits (empty without any): two grants of the same role and source differ only by it, and
    /// storage keys them by it.
    /// </summary>
    [JsonIgnore]
    public string Key => IsEmpty ? "" : string.Join(";",
        $"site={Site}", $"subtree={Subtree}", $"types={(Types is null ? "*" : string.Join(",", Types.Order(StringComparer.Ordinal)))}",
        $"locales={(Locales is null ? "*" : string.Join(",", Locales.Order(StringComparer.Ordinal)))}", $"own={(OwnOnly ? "1" : "0")}");

    /// <summary>
    /// Limits are equal when they limit the same way (<see cref="Key"/>): lists compare by what they hold, not by reference,
    /// so an unchanged grant isn't taken for a removed one and an added one (M21-B's verification).
    /// </summary>
    public bool Equals(GrantLimits? other) => other is not null && Key == other.Key && (Types is null) == (other.Types is null) && (Locales is null) == (other.Locales is null);

    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);

    /// <summary>The same limits with lists sorted and duplicates removed (empty lists stay empty: they cover nothing).</summary>
    public GrantLimits Normalized() => this with
    {
        Site = Site is { Length: 0 } ? null : Site,
        Types = Types is null ? null : [.. Types.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
        Locales = Locales is null ? null : [.. Locales.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
    };

    /// <summary>
    /// Whether these limits cover an entry at a place (<see cref="EntryPlace"/>) for <paramref name="actorId"/>: in the site
    /// (an entry of no site is in none), under the subtree, of a type and in locales the limits name, and the actor's own
    /// when they say so.
    /// </summary>
    public bool Covers(EntryPlace place, string actorId)
    {
        ArgumentNullException.ThrowIfNull(place);
        if (Site is not null && place.Site != Site)
        {
            return false;
        }
        if (Subtree is { } root && !place.Chain.Contains(root))
        {
            return false;
        }
        if (Types is not null && !Types.Contains(place.Type, StringComparer.Ordinal))
        {
            return false;
        }
        if (Locales is not null && place.Locales.Any(l => l is null || !Locales.Contains(l, StringComparer.Ordinal)))
        {
            return false;
        }
        return !OwnOnly || place.CreatedBy == actorId;
    }

    /// <summary>
    /// Whether these limits are no narrower than <paramref name="other"/>'s: every entry <paramref name="other"/> covers,
    /// these cover too. <paramref name="subtreeChain"/> is the chain of <paramref name="other"/>'s subtree page as the
    /// shared draft places it (the page and the pages and anchors above it), for a subtree limit inside this one.
    /// </summary>
    public bool Contains(GrantLimits other, IReadOnlyCollection<Guid> subtreeChain)
    {
        ArgumentNullException.ThrowIfNull(other);
        ArgumentNullException.ThrowIfNull(subtreeChain);
        if (Site is not null && other.Site != Site)
        {
            return false;
        }
        if (Subtree is { } root && (other.Subtree is null || !(other.Subtree == root || subtreeChain.Contains(root))))
        {
            return false;
        }
        if (Types is not null && (other.Types is null || other.Types.Any(t => !Types.Contains(t, StringComparer.Ordinal))))
        {
            return false;
        }
        if (Locales is not null && (other.Locales is null || other.Locales.Any(l => !Locales.Contains(l, StringComparer.Ordinal))))
        {
            return false;
        }
        // Own entries are the holder's: a grant over one person's entries covers nothing of another's (M21-B's
        // verification), so an own-only grant contains no grant to give.
        return !OwnOnly;
    }
}

/// <summary>A role granted with its limits (none: everywhere).</summary>
public sealed record GrantedRole(string Role, GrantLimits Limits);

/// <summary>
/// One of an actor's grants as it applies to a request: the permissions it gives (narrowed by the token's scopes, and, for
/// a limited grant, to <see cref="Permissions.Limitable"/> ones) and its limits.
/// </summary>
public sealed record ActorGrant(IReadOnlyList<string> Permissions, GrantLimits Limits)
{
    /// <summary>Whether this grant gives the permission at all.</summary>
    public bool Allows(string permission) =>
        (Limits.IsEmpty || Access.Permissions.Limitable(permission)) && AccessRules.Allows(Permissions, permission);
}

/// <summary>
/// Where an entry is, for grant limits, in the layer an operation writes (ADR 0033): its site, its type, the locales the
/// operation touches (null for the invariant part), who created it, and its chain: the entry, the pages above it in the
/// layer's tree, and for an anchored route the anchor's page and the pages above that. An entry without a route has
/// only itself in its chain, so no subtree covers it.
/// </summary>
public sealed record EntryPlace(Guid Entry, string? Site, string Type, IReadOnlyList<string?> Locales, string? CreatedBy, IReadOnlyList<Guid> Chain);
