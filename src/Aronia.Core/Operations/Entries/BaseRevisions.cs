using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Problems;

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

    /// <summary>The view a write goes to, in a sentence: <c>the shared draft</c>, or the changeset with its id.</summary>
    public static string View(ResolvedTarget target) =>
        target.Changeset is { } changeset ? $"the changeset {ChangesetLabels.Of(changeset)} ({changeset.Id})" : "the shared draft";

    /// <summary>
    /// The hint and the fix: read the entry in the write's view, then do <paramref name="then"/>, which follows "and". An agent's
    /// changeset that this write opened isn't there to read once the write is refused, so the caller creates one first.
    /// </summary>
    public static (string Hint, ProblemFix Fix) Reread(OperationContext ctx, LoadedEntry loaded, string? locale, ResolvedTarget target, string then)
    {
        if (target.Changeset is { } opened && ctx.CreatedChangesets.Contains(opened.Id))
        {
            return ("The write goes to a changeset of your own, which isn't open yet, so there is no revision of it to read; the shared draft's doesn't count there. " +
                    $"Create a changeset (changesets.create), read the entry with its id as changeset (entries.get), and {then}, naming the same changeset.",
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
        var undrafted = loaded.PartsFor(locale).All(p => p.Draft is null)
            ? " The changeset has no draft of it yet, so that shows what is published, without the shared draft's changes."
            : "";
        return ($"The write goes to a changeset, which has revisions of its own: read the entry there (entries.get with changeset {changeset.Id}), and {then}.{undrafted}",
            new ProblemFix("entries.get", input));
    }
}
