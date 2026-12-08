namespace Aronia.Schema;

/// <summary>The kinds of step in a route pattern.</summary>
public enum RouteTokenKind
{
    /// <summary>The tree parent's path (<c>.Parent()</c>): a tree page.</summary>
    Parent,

    /// <summary>The entry's slug (<c>.Slug()</c>).</summary>
    Slug,

    /// <summary>A fixed segment (<c>.Literal("products")</c>).</summary>
    Literal,

    /// <summary>A value of one of the entry's own fields (<c>.Segment(a =&gt; a.PublishedOn, "yyyy")</c>).</summary>
    Field,

    /// <summary>A field of the entry a required reference points to (<c>.Segment(p =&gt; p.Category, c =&gt; c.Slug)</c>): an anchor.</summary>
    Reference,

    /// <summary>The page a site singleton's reference points to (<c>.MountedAt&lt;SiteSettings&gt;(s =&gt; s.NewsPage)</c>): an anchor.</summary>
    Mount,
}

/// <summary>One step of a route pattern, parsed from its manifest token.</summary>
/// <param name="Kind">The step's kind.</param>
/// <param name="Text">A literal's segment.</param>
/// <param name="Field">A field segment's field, a reference segment's reference field, or a mount's settings field.</param>
/// <param name="Format">A date segment's format.</param>
/// <param name="TargetField">A reference segment's field on the referenced entry.</param>
/// <param name="SettingsType">A mount's singleton settings type.</param>
public sealed record RouteToken(RouteTokenKind Kind, string? Text = null, string? Field = null, string? Format = null, string? TargetField = null, string? SettingsType = null);

/// <summary>
/// A page type's route pattern (docs/spec/03-content-model.md#route-patterns, ADR 0016). A tree page's routes are full
/// paths; any other page's routes are stored relative to its anchor (a mount page, or the prefix up to a segment taken
/// from a referenced entry), when it has one.
/// </summary>
public sealed class RouteSchema
{
    private RouteSchema(string typeKey, IReadOnlyList<RouteToken> tokens)
    {
        Tokens = tokens;
        IsTree = tokens.Any(t => t.Kind == RouteTokenKind.Parent);
        Mount = tokens.FirstOrDefault(t => t.Kind == RouteTokenKind.Mount);
        Reference = tokens.FirstOrDefault(t => t.Kind == RouteTokenKind.Reference);
        AnchorKey = Mount is { } mount ? MountKey(mount.SettingsType!, mount.Field!)
            : Reference is { } reference ? $"ref:{typeKey}.{reference.Field}"
            : null;
        var anchorAt = Mount is not null ? tokens.ToList().IndexOf(Mount) : Reference is not null ? tokens.ToList().IndexOf(Reference) : -1;
        BeforeAnchor = anchorAt < 0 ? [] : [.. tokens.Take(anchorAt)];
        AfterAnchor = [.. tokens.Skip(anchorAt + 1)];
    }

    public IReadOnlyList<RouteToken> Tokens { get; }

    /// <summary>Whether the pattern follows the tree parent: a tree page, with a full path and a placement.</summary>
    public bool IsTree { get; }

    /// <summary>The mount step, when the pattern is mounted under a page chosen in a site singleton.</summary>
    public RouteToken? Mount { get; }

    /// <summary>The reference segment, when the pattern takes a segment from a referenced entry.</summary>
    public RouteToken? Reference { get; }

    /// <summary>
    /// The anchor's key, shared by every route stored relative to the same kind of anchor: <c>mount:{settings}.{field}</c>
    /// for a mount, <c>ref:{type}.{field}</c> for a reference prefix (one anchor row per referenced entry). Null when the
    /// routes aren't anchored.
    /// </summary>
    public string? AnchorKey { get; }

    /// <summary>The steps before the anchor: literals, for a reference prefix.</summary>
    public IReadOnlyList<RouteToken> BeforeAnchor { get; }

    /// <summary>The steps after the anchor (all of them without one): the rest of the path.</summary>
    public IReadOnlyList<RouteToken> AfterAnchor { get; }

    public static string MountKey(string settingsType, string field) => $"mount:{settingsType}.{field}";

    /// <summary>The settings type and field of a mount's anchor key.</summary>
    public static bool TryParseMountKey(string key, out string settingsType, out string field)
    {
        settingsType = field = "";
        var dot = key.IndexOf('.', StringComparison.Ordinal);
        if (!key.StartsWith("mount:", StringComparison.Ordinal) || dot < 0)
        {
            return false;
        }
        settingsType = key[6..dot];
        field = key[(dot + 1)..];
        return true;
    }

    internal static RouteSchema Parse(string typeKey, IReadOnlyList<string> tokens)
    {
        var parsed = new List<RouteToken>();
        foreach (var token in tokens)
        {
            var parts = token.Split(':');
            parsed.Add(parts[0] switch
            {
                "parent" when parts.Length == 1 => new RouteToken(RouteTokenKind.Parent),
                "slug" when parts.Length == 1 => new RouteToken(RouteTokenKind.Slug),
                "literal" when parts.Length == 2 => new RouteToken(RouteTokenKind.Literal, Text: parts[1]),
                "field" when parts.Length is 2 or 3 => new RouteToken(RouteTokenKind.Field, Field: parts[1], Format: parts.Length == 3 ? parts[2] : null),
                "ref" when parts.Length == 3 => new RouteToken(RouteTokenKind.Reference, Field: parts[1], TargetField: parts[2]),
                "mount" when parts.Length == 3 => new RouteToken(RouteTokenKind.Mount, Field: parts[2], SettingsType: parts[1]),
                _ => throw new InvalidManifestException($"The page type '{typeKey}' has the route token '{token}', which this version of Aronia doesn't know."),
            });
        }
        if (parsed.Count(t => t.Kind == RouteTokenKind.Slug) != 1 || parsed[^1].Kind != RouteTokenKind.Slug)
        {
            throw new InvalidManifestException($"The route pattern of '{typeKey}' must end with its slug.");
        }
        if (parsed.Count(t => t.Kind is RouteTokenKind.Mount or RouteTokenKind.Reference) > 1)
        {
            throw new InvalidManifestException($"The route pattern of '{typeKey}' has more than one anchor.");
        }
        return new RouteSchema(typeKey, parsed);
    }
}
