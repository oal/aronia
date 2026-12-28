using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;

namespace Aronia.Operations.Entries;

/// <summary>
/// Why entries can't be published together (<c>entries.publish</c> with <c>with</c>): the problems of every one of them as one problem,
/// where each error names the entry it is about.
/// </summary>
internal static class PublishRefusal
{
    /// <param name="problems">At least one, as the pipeline found them.</param>
    /// <param name="ids">The entries published, in the order given: the problems are told in it.</param>
    public static ProblemException Of(OperationContext ctx, IReadOnlyList<ChangesetProblem> problems, IReadOnlyList<Guid> ids)
    {
        var order = ids.Index().ToDictionary(i => i.Item, i => i.Index);
        // Withheld one by one: each is about a type and a site of its own, which the problem made of them isn't.
        var told = problems
            .OrderBy(p => p.Entry is { } entry ? order.GetValueOrDefault(entry, ids.Count) : ids.Count)
            .Select(p => (Entry: p.Entry is { } entry && order.ContainsKey(entry) ? p.Entry : null, Problem: EntryLoader.Withhold(ctx.Actor, ctx.Schema, p.Problem)))
            .ToList();
        List<ProblemError> errors = [.. told.SelectMany(p => ErrorsOf(p.Entry, p.Problem))];
        var first = told[0].Problem;
        if (told.Count == 1)
        {
            return new ProblemException(first with { Errors = errors, Extensions = Warned(ctx, first.Extensions) }) { Entry = told[0].Entry };
        }
        return new ProblemException(first with
        {
            Title = "The entries can't be published",
            Detail = string.Join(" ", told.Select(p => p.Problem.Detail ?? p.Problem.Title).Distinct()),
            Hint = "Fix what 'errors' says of each entry, or publish without those entries.",
            Fix = null,
            Errors = errors,
            Extensions = Warned(ctx, Extensions(told.Select(p => p.Problem))),
            EntryType = null,
            EntrySite = null,
        });
    }

    /// <summary>
    /// The extensions with what publishing would warn about (<c>warnings</c>, as a result has them): where an approval is needed, or
    /// something else is wrong too, the refusal is the only answer whoever publishes gets.
    /// </summary>
    private static JsonObject? Warned(OperationContext ctx, JsonObject? extensions)
    {
        if (ctx.Warnings.Count == 0)
        {
            return extensions;
        }
        var warned = (JsonObject?)extensions?.DeepClone() ?? [];
        warned["warnings"] = new JsonArray([.. EntryLoader.WithholdWarnings(ctx.Actor, ctx.Schema, null, ctx.Warnings)
            .Select(w => JsonSerializer.SerializeToNode(w, AroniaJson.Context.WriteWarning))]);
        return warned;
    }

    /// <summary>A problem's errors, naming the entry; one that has none (a refusal, say) is an error of its own.</summary>
    private static IEnumerable<ProblemError> ErrorsOf(Guid? entry, Problem problem) =>
        problem.Errors.Count == 0
            ? [new ProblemError("/entry", problem.Reason ?? problem.Code.WireName(), problem.Detail ?? problem.Title) { Entry = entry }]
            : problem.Errors.Select(e => e.Entry is null ? e with { Entry = entry } : e);

    /// <summary>The conflicts of every entry (each names its entry), and of anything else the first problem's.</summary>
    private static JsonObject? Extensions(IEnumerable<Problem> problems)
    {
        JsonObject? merged = null;
        foreach (var (key, value) in problems.SelectMany(p => p.Extensions ?? []))
        {
            merged ??= [];
            if (key == "fields" && merged[key] is JsonArray fields && value is JsonArray more)
            {
                foreach (var field in more)
                {
                    fields.Add(field?.DeepClone());
                }
            }
            else if (!merged.ContainsKey(key))
            {
                merged[key] = value?.DeepClone();
            }
        }
        return merged;
    }
}
