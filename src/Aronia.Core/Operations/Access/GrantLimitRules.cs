using Aronia.Problems;

namespace Aronia.Operations.Access;

/// <summary>
/// The one decision about grant limits (docs/spec/09-security.md#grant-limits-m21, ADR 0033), which the executor's policy
/// makes by default (<see cref="IOperationPolicy.AuthorizeEntries"/>): every entry at its place must be covered, for every
/// permission asked, by one of the actor's grants that gives the permission and whose limits all cover the place.
/// </summary>
public static class GrantLimitRules
{
    /// <summary>The most entries a refusal names (it says how many there are).</summary>
    public const int MaxNamed = 20;

    public static Problem? Decide(Actor actor, OperationDescriptor operation, IReadOnlyList<string> permissions, IReadOnlyList<EntryPlace> places)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(places);
        var refused = new List<(EntryPlace Place, string Permission)>();
        foreach (var place in places)
        {
            if (permissions.FirstOrDefault(p => !actor.MayAt(p, place)) is { } missing)
            {
                refused.Add((place, missing));
            }
        }
        if (refused.Count == 0)
        {
            return null;
        }
        var who = actor.Name ?? actor.Id;
        var detail = refused.Count == 1
            ? $"'{operation.Name}' needs the permission '{refused[0].Permission}' for the entry '{refused[0].Place.Entry}' where it is, and none of {who}'s grants gives it there (their limits leave it out)."
            : $"'{operation.Name}' needs permissions for {refused.Count} entries where they are that none of {who}'s grants gives there (their limits leave them out).";
        return Fail.Refused(RefusedReason.MissingPermission, detail,
            "Change only entries your grants cover (their site, subtree, types, locales or your own entries), or ask for a grant that covers these. Don't try to reach the same result through another operation.",
            [.. refused.Take(MaxNamed).Select(r => new ProblemError($"/entries/{r.Place.Entry}", "missingPermission", $"needs '{r.Permission}' here") { Entry = r.Place.Entry })]).Problem;
    }
}
