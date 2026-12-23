using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Problems;

namespace Aronia.Operations.Entries;

/// <summary>
/// The refusal of a tree that would have a page among its own ancestors (<c>treeCycle</c>): it names the pages involved in its
/// <c>pages</c> extension (<c>entry</c>, <c>type</c>, <c>title</c>), each under the next and the last under the first, so a
/// person gets links to them and an agent knows what to move (#222).
/// </summary>
internal static class TreeCycles
{
    /// <summary>The most pages a refusal names.</summary>
    public const int MaxPages = 100;

    private const string Pages = "pages";

    private const string EntrySite = "entrySite";

    /// <summary>
    /// The refusal of a page whose new ancestors, from its parent up, lead back to it. <paramref name="publishing"/> is a changeset's
    /// publish: the changeset's moves and the tree they publish into make the loop together, though each move was fine where it was
    /// made, so the way out is a move in the changeset (<c>acrossLayers</c>).
    /// </summary>
    /// <param name="page">The page that moves.</param>
    /// <param name="ancestors">Its new parent and the pages above it, up to the page itself (left out); empty for a page under itself.</param>
    /// <param name="layer">The changeset whose titles the pages go by, or null for the shared draft's.</param>
    public static async ValueTask<ProblemException> RefusalAsync(OperationContext ctx, Guid page, IReadOnlyList<Guid> ancestors, Guid? layer, bool publishing, CancellationToken ct)
    {
        var parent = ancestors.Count > 0 ? ancestors[0] : page;
        List<Guid> ids = [page, .. ancestors.Take(MaxPages - 1)];
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct).ConfigureAwait(false);
        var pages = new JsonArray();
        foreach (var id in ids)
        {
            var input = inputs.GetValueOrDefault(id);
            pages.Add((JsonNode)new JsonObject
            {
                ["entry"] = id.ToString(), ["type"] = input?.Entry.Type, ["title"] = input is null ? null : EntryLoader.TitleIn(ctx, input, layer),
            });
        }
        var extensions = new JsonObject { [Pages] = pages };
        IReadOnlyList<ProblemError> errors = [new ProblemError("/parent", "treeCycle", "The parent is in the page's subtree") { Entry = page }];
        if (!publishing)
        {
            return Fail.Validation(ValidationReason.TreeCycle, "The page can't move there",
                $"'{parent}' is '{page}' or one of its descendants, so the page would be its own ancestor.",
                "Choose a parent outside the page's subtree.", errors, extensions: extensions);
        }
        extensions["acrossLayers"] = true;
        return Fail.Validation(ValidationReason.TreeCycle, "The changeset's moves make a loop of pages",
            $"The changeset puts '{page}' under '{parent}', which would itself be under '{page}' once it publishes, so the page would be its own ancestor.",
            "In the changeset, move one of these pages out of the loop, under a page that isn't one of them or below them (entries.move with the changeset).", errors, extensions: extensions);
    }

    /// <summary>
    /// A problem as it is kept (a failed changeset's, a run's): without its pages' titles, which were read with the rights of whoever
    /// it stopped, while others read it later with their own. The ids stay, and the site of the entry it is about is kept with it
    /// (<see cref="Shown"/>).
    /// </summary>
    public static JsonObject ToStored(Problem problem)
    {
        var stored = (JsonObject)JsonSerializer.SerializeToNode(problem, AroniaJson.Context.Problem)!;
        foreach (var page in PagesOf(stored["extensions"] as JsonObject))
        {
            page.Remove("title");
        }
        if (problem.EntrySite is { } site)
        {
            stored[EntrySite] = site;
        }
        return stored;
    }

    /// <summary>A kept problem as the actor gets it: whole, or without what it says of an entry in a site they don't read.</summary>
    public static JsonObject? Shown(Actor actor, JsonObject? stored)
    {
        if (stored?[EntrySite] is not { } site)
        {
            return stored;
        }
        var shown = (JsonObject)stored.DeepClone();
        shown.Remove(EntrySite);
        return actor.ReadsSite((string?)site)
            ? shown
            : (JsonObject)JsonSerializer.SerializeToNode(
                EntryLoader.WithholdSite(actor, shown.Deserialize(AroniaJson.Context.Problem)! with { EntrySite = (string?)site }), AroniaJson.Context.Problem)!;
    }

    /// <summary>The pages a problem's extensions name, if any.</summary>
    public static IEnumerable<JsonObject> PagesOf(JsonObject? extensions) => (extensions?[Pages] as JsonArray ?? []).OfType<JsonObject>();
}
