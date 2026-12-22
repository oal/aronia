using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// What a refused <c>baseRevision</c> tells the caller (docs/spec/06-api.md#concurrency-and-idempotency). An entry has a
/// revision per view (the shared draft's, and each changeset's), so the problem names the view the write goes to, and its
/// fix reads the entry there: reading it as before, in another view, would give the same revision again.
/// </summary>
internal static class BaseRevisions
{
    /// <summary>The <c>baseRevision</c> input's description.</summary>
    public const string Description =
        "The sys.revision of the entry as last read where this write goes: from entries.get with the same changeset, or without one for the shared draft. Each has revisions of its own.";

    /// <summary>
    /// The view a write goes to, in a sentence: <c>the shared draft</c>, or the changeset with its id. A changeset the write itself
    /// opened is gone once the write is refused, so it is named without an id.
    /// </summary>
    public static string View(OperationContext ctx, ResolvedTarget target) => target.Changeset switch
    {
        null => "the shared draft",
        { } changeset when IsNew(ctx, changeset) => "a new changeset of your own",
        { } changeset => $"the changeset {ChangesetLabels.Of(changeset)} ({changeset.Id})",
    };

    /// <summary>
    /// The hint and the fix: read the entry in the write's view, then do <paramref name="then"/>, which follows "and". An agent's
    /// changeset that this write opened isn't there to read once the write is refused, so the caller creates one first.
    /// A write that gives the <paramref name="wholePart"/> takes nothing from the shared draft, so nothing is said of that.
    /// </summary>
    public static (string Hint, ProblemFix Fix) Reread(OperationContext ctx, LoadedEntry loaded, string? locale, ResolvedTarget target, string then, bool wholePart = false)
    {
        if (target.Changeset is { } opened && IsNew(ctx, opened))
        {
            return ("The write goes to a changeset of your own, which isn't open yet, so there is no revision of it to read; the shared draft's doesn't count there. " +
                    "Create one changeset for this work (changesets.create), or use one you already created for it. " +
                    $"Read the entry with its id as changeset (entries.get), and {then}. Name that changeset in every later write of this work too.{Undrafted(loaded, locale, wholePart)}",
                new ProblemFix("changesets.create", new JsonObject { ["title"] = $"Changes by {ctx.Actor.Client ?? "an agent"}" }));
        }

        var input = new JsonObject { ["entry"] = loaded.Entry.Id.ToString() };
        if (locale is not null)
        {
            input["locale"] = locale;
        }
        if (target.Changeset is not { } changeset)
        {
            return ($"The write goes to the shared draft: read the entry there (entries.get without a changeset), and {then}.", new ProblemFix("entries.get", input));
        }
        input["changeset"] = changeset.Id.ToString();
        return ($"The write goes to a changeset, which has revisions of its own: read the entry there (entries.get with changeset {changeset.Id}), and {then}.{Undrafted(loaded, locale, wholePart)}",
            new ProblemFix("entries.get", input));
    }

    private static bool IsNew(OperationContext ctx, ChangesetRow changeset) => ctx.CreatedChangesets.Contains(changeset.Id);

    /// <summary>
    /// What the read shows of parts the changeset has no draft of. For a part that isn't published, it isn't what the write starts
    /// from: the fork copies the shared draft (<see cref="Forking.Fork"/>).
    /// </summary>
    private static string Undrafted(LoadedEntry loaded, string? locale, bool wholePart)
    {
        var text = "";
        List<PartState> parts = [.. loaded.PartsFor(locale)];
        if (parts.All(p => p.Draft is null) && parts.Any(p => p.Published is not null))
        {
            text += " The changeset has no draft of it yet, so that shows what is published, without the shared draft's changes.";
        }
        foreach (var part in parts.Where(p => p.Draft is null && p.Published is null && p.SharedDraft is not null))
        {
            var name = parts.Count == 1 ? "The entry" : part.IsInvariant ? "The entry's invariant part" : $"The entry's '{part.Locale}' variant";
            text += part.Base is null
                ? $" {name} was never published and has no draft in the changeset yet, so that shows its default values, not the shared draft's."
                : $" {name} isn't published and has no draft in the changeset yet, so that shows it as it was last published, without the shared draft's changes.";
            if (!wholePart)
            {
                text += " A write to it there starts from the shared draft: it takes the shared draft's values for the fields it doesn't set.";
            }
        }
        return text;
    }
}
