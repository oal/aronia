using System.Text;

namespace Aronia.Content;

/// <summary>
/// Who may read an entry on the Query API (docs/spec/09-security.md#visibility-m20): a list of requirements that must all
/// hold, each a list of names any of which admits a reader. A name is <c>signedIn</c> (any signed-in reader) or a
/// visibility group (a reader in it, who is signed in too). No requirement is <c>public</c>.
/// <para>
/// An entry's own visibility is one requirement (or none); its <b>effective</b> visibility adds its type's minimum and,
/// for a tree page, every ancestor's (<see cref="And"/>), so a reader must be admitted at every level. Stored and
/// compared in a canonical text form (<see cref="Encoded"/>): <c>public</c>, or the requirements joined by <c>&amp;</c>,
/// each one's names joined by <c>|</c>, sorted (<c>members|staff&amp;vip</c>). A single requirement of a single name is
/// that name, the form the read model's <c>visibility</c> column had before M20, which the SQL function
/// <c>visibility_admits</c> reads the same way.
/// </para>
/// </summary>
public sealed class VisibilityRule : IEquatable<VisibilityRule>
{
    public const string PublicName = "public";
    public const string SignedInName = "signedIn";

    private VisibilityRule(IReadOnlyList<IReadOnlyList<string>> requirements)
    {
        Requirements = requirements;
        Encoded = requirements.Count == 0 ? PublicName : string.Join("&", requirements.Select(r => string.Join("|", r)));
        Names = [.. requirements.SelectMany(r => r).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Everyone may read it.</summary>
    public static VisibilityRule Public { get; } = new([]);

    /// <summary>Any signed-in reader.</summary>
    public static VisibilityRule SignedIn { get; } = new([[SignedInName]]);

    /// <summary>The requirements, canonical: sorted, none implied by another, each with its names sorted.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Requirements { get; }

    /// <summary>The canonical text form (stored in the read model's <c>visibility</c> column).</summary>
    public string Encoded { get; }

    public bool IsPublic => Requirements.Count == 0;

    /// <summary>
    /// An own visibility as an operation takes it (<c>["public"]</c>, <c>["signedIn"]</c>, or group names, any of which
    /// admits a reader). Throws <see cref="ArgumentException"/> on an empty list or a mix of <c>public</c> with others;
    /// whether the groups are declared is the caller's check.
    /// </summary>
    public static VisibilityRule Of(IEnumerable<string> names)
    {
        var list = names.Select(n => n.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("A visibility names public, signedIn or at least one group.");
        }
        if (list.Contains(PublicName))
        {
            return list.Count == 1 ? Public : throw new ArgumentException("public can't be combined with other names.");
        }
        if (list.FirstOrDefault(n => n != SignedInName && !VisibilityGroupNames.IsName(n)) is { } invalid)
        {
            throw new ArgumentException($"'{invalid}' isn't a visibility group's name ({VisibilityGroupNames.Rule}).");
        }
        return Canonical([list]);
    }

    /// <summary>Reads <see cref="Encoded"/> (null or empty is public).</summary>
    public static VisibilityRule Parse(string? encoded)
    {
        if (string.IsNullOrEmpty(encoded) || encoded == PublicName)
        {
            return Public;
        }
        if (encoded == SignedInName)
        {
            return SignedIn;
        }
        return Canonical([.. encoded.Split('&').Select(r => (IReadOnlyList<string>)[.. r.Split('|')])]);
    }

    /// <summary>A reader must be admitted by both.</summary>
    public VisibilityRule And(VisibilityRule other) =>
        other.IsPublic ? this : IsPublic ? other : Canonical([.. Requirements, .. other.Requirements]);

    /// <summary>
    /// Whether a reader is admitted: <paramref name="reader"/> holds what it unlocks (<c>public</c>, <c>signedIn</c> for a
    /// signed-in reader, and its groups).
    /// </summary>
    public bool Admits(IReadOnlySet<string> reader) =>
        Requirements.All(r => r.Any(reader.Contains));

    /// <summary>Whether every reader this admits is admitted by <paramref name="other"/> (this is as narrow or narrower).</summary>
    public bool Implies(VisibilityRule other) =>
        other.Requirements.All(c => Requirements.Any(d => RequirementImplies(d, c)));

    /// <summary>Whether going from <paramref name="before"/> to this lets a reader in that wasn't (widening needs confirming).</summary>
    public bool Widens(VisibilityRule before) => !Implies(before);

    /// <summary>The names of every requirement (the groups and <c>signedIn</c> it mentions).</summary>
    public IEnumerable<string> Names { get; }

    /// <summary>The same rule with group names mapped (a schema plan's renames); names the map doesn't hold stay.</summary>
    public VisibilityRule Rename(IReadOnlyDictionary<string, string> renames) =>
        IsPublic ? this : Canonical([.. Requirements.Select(r => (IReadOnlyList<string>)[.. r.Select(n => renames.GetValueOrDefault(n, n))])]);

    /// <summary>An own visibility (at most one requirement) as operations show it: <c>["public"]</c>, or its names.</summary>
    public IReadOnlyList<string> ToNames() => IsPublic ? [PublicName] : Requirements.Count == 1 ? Requirements[0] : [.. Names];

    // A requirement d implies c when every name in d implies a name in c: a group implies itself and signedIn (a reader in
    // a group is signed in); signedIn implies only itself.
    private static bool RequirementImplies(IReadOnlyList<string> d, IReadOnlyList<string> c)
    {
        var signedIn = c.Contains(SignedInName);
        return d.All(n => signedIn || c.Contains(n));
    }

    private static VisibilityRule Canonical(IEnumerable<IReadOnlyList<string>> requirements)
    {
        var normalised = new List<IReadOnlyList<string>>();
        foreach (var requirement in requirements)
        {
            var names = requirement.Where(n => n != PublicName).Distinct(StringComparer.Ordinal).ToList();
            if (requirement.Contains(PublicName) || names.Count == 0)
            {
                // public, or nothing: anyone meets it.
                continue;
            }
            // signedIn or a group is signedIn: every group implies it.
            normalised.Add(names.Contains(SignedInName) ? [SignedInName] : [.. names.Order(StringComparer.Ordinal)]);
        }
        // Distinct requirements never imply each other both ways, so c goes when another implies it.
        var distinct = normalised.DistinctBy(Key, StringComparer.Ordinal).ToList();
        var kept = distinct.Where(c => !distinct.Any(d => !ReferenceEquals(d, c) && RequirementImplies(d, c))).ToList();
        if (kept.Count == 0)
        {
            return Public;
        }
        return new VisibilityRule([.. kept.OrderBy(Key, StringComparer.Ordinal)]);
    }

    private static string Key(IReadOnlyList<string> requirement) => string.Join("|", requirement);

    public bool Equals(VisibilityRule? other) => other is not null && Encoded == other.Encoded;

    public override bool Equals(object? obj) => obj is VisibilityRule other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Encoded);

    public static bool operator ==(VisibilityRule? left, VisibilityRule? right) => left is null ? right is null : left.Equals(right);

    public static bool operator !=(VisibilityRule? left, VisibilityRule? right) => !(left == right);

    public override string ToString() => Encoded;

    /// <summary>The rule in words, for messages: <c>signed-in readers</c>, <c>readers in members or staff</c>, joined with "and".</summary>
    public string Describe()
    {
        if (IsPublic)
        {
            return "everyone";
        }
        var text = new StringBuilder();
        foreach (var requirement in Requirements)
        {
            if (text.Length > 0)
            {
                text.Append(", and ");
            }
            text.Append(requirement is [SignedInName] ? "signed-in readers" : "readers in " + string.Join(" or ", requirement));
        }
        return text.ToString();
    }
}
