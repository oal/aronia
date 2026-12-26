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

    /// <summary>
    /// The same decision for a site before anything of it is read: every permission asked must be given by a grant that reaches
    /// the site. Its refusal names the site and no entry.
    /// </summary>
    public static Problem? DecideSite(Actor actor, OperationDescriptor operation, IReadOnlyList<string> permissions, string site)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(site);
        if (permissions.FirstOrDefault(p => !actor.MayIn(p, site)) is not { } denied)
        {
            return null;
        }
        var who = actor.Name ?? actor.Id;
        return Fail.Refused(RefusedReason.MissingPermission,
            $"'{operation.Name}' needs the permission '{denied}' in the site '{site}', and none of {who}'s grants gives it there.",
            "Create only in sites your grants cover, or ask for a grant that covers this one. Don't try to reach the same result through another operation.",
            [new ProblemError("/site", "missingPermission", $"needs '{denied}' in '{site}'")]).Problem;
    }

    public static Problem? Decide(Actor actor, OperationDescriptor operation, IReadOnlyList<string> permissions, IReadOnlyList<EntryPlace> places)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(places);
        var refused = new List<(EntryPlace Place, string Permission)>();
        foreach (var place in places)
        {
            if (permissions.FirstOrDefault(p => !actor.MayAt(p, place)) is { } denied)
            {
                refused.Add((place, denied));
            }
        }
        if (refused.Count == 0)
        {
            return null;
        }
        var who = actor.Name ?? actor.Id;
        var withToken = actor.TokenId is null ? "" : " with this token";
        // A permission none of the actor's grants gives anywhere is a plain missing permission, not a grant limit.
        var missing = refused.Where(r => !actor.HasPermission(r.Permission)).ToList();
        var limited = refused.Where(r => actor.HasPermission(r.Permission)).ToList();
        string detail;
        string hint;
        if (limited.Count == 0)
        {
            var lacks = missing.Select(r => r.Permission).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            detail = refused.Count == 1
                ? $"'{operation.Name}' needs the permission '{missing[0].Permission}' for the entry '{missing[0].Place.Entry}', which {who} doesn't have{withToken}."
                : $"'{operation.Name}' needs the permission{(lacks.Count == 1 ? $" '{lacks[0]}'" : "s " + string.Join(", ", lacks.Select(p => $"'{p}'")))} for {refused.Count} entries, which {who} doesn't have{withToken}.";
            hint = "Ask for a role (or a token) that has it. Don't try to reach the same result through another operation.";
        }
        else if (missing.Count == 0)
        {
            detail = refused.Count == 1
                ? $"'{operation.Name}' needs the permission '{refused[0].Permission}' for the entry '{refused[0].Place.Entry}' where it is, and none of {who}'s grants gives it there (their limits leave it out)."
                : $"'{operation.Name}' needs permissions for {refused.Count} entries where they are that none of {who}'s grants gives there (their limits leave them out).";
            hint = "Change only entries your grants cover (their site, subtree, types, locales or your own entries), or ask for a grant that covers these. Don't try to reach the same result through another operation.";
        }
        else
        {
            var lacks = missing.Select(r => r.Permission).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            detail = $"'{operation.Name}' needs permissions for {refused.Count} entries: {who} doesn't have {string.Join(", ", lacks.Select(p => $"'{p}'"))}{withToken}, and the limits on {who}'s grants leave {limited.Count} out.";
            hint = "Ask for a role (or a token) that has the permissions, and change only entries your grants cover (their site, subtree, types, locales or your own entries). Don't try to reach the same result through another operation.";
        }
        return Fail.Refused(RefusedReason.MissingPermission, detail, hint,
            [.. refused.Take(MaxNamed).Select(r => new ProblemError($"/entries/{r.Place.Entry}", "missingPermission",
                actor.HasPermission(r.Permission) ? $"needs '{r.Permission}' here" : $"needs '{r.Permission}'") { Entry = r.Place.Entry })]).Problem;
    }
}
