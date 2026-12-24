namespace Aronia.EntityFrameworkCore;

/// <summary>Where the key history says a field's or type's key went.</summary>
internal static class KeyHistory
{
    /// <summary>
    /// Whether a source key outside the code key and its declared earlier keys (<c>[RenamedFrom]</c>) leads to the code
    /// key in the history: another field was renamed into it, directly or through a chain.
    /// </summary>
    public static bool AnotherRenamedInto(IReadOnlyDictionary<string, string>? renames, string key, IEnumerable<string> declaredEarlier)
    {
        if (renames is not { Count: > 0 })
        {
            return false;
        }
        var declared = new HashSet<string>(declaredEarlier, StringComparer.Ordinal) { key };
        return renames.Keys.Any(source => !declared.Contains(source) && LeadsTo(renames, source, key));
    }

    /// <summary>Whether the renames lead from one key to another, directly or through a chain.</summary>
    public static bool LeadsTo(IReadOnlyDictionary<string, string>? renames, string source, string target)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = source; seen.Add(current);)
        {
            if (current == target)
            {
                return true;
            }
            if (renames is null || !renames.TryGetValue(current, out var next))
            {
                return false;
            }
            current = next;
        }
        return false;
    }
}
