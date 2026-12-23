using Aronia.Problems;

namespace Aronia.Query;

/// <summary>
/// What expanding references brings into one answer, counted as it is brought in (docs/spec/06-api.md#paging-selection-filtering):
/// shared components, stubs, and the entries a selection expands, at every level, as the size of their JSON. The items of a
/// listing, a batch's sub-queries and a GraphQL operation's root fields share one; an answer that goes over it is refused.
/// </summary>
public sealed class ExpansionBudget(long limit)
{
    private long _brought;

    /// <summary>Whether more was asked for than there is room for: the whole request is refused then.</summary>
    public bool Exceeded => Interlocked.Read(ref _brought) > limit;

    /// <summary>Counts what is about to be brought in; throws <see cref="Refusal"/> when it doesn't fit.</summary>
    internal void Take(long size)
    {
        if (Interlocked.Add(ref _brought, size) > limit)
        {
            throw Refusal();
        }
    }

    public ProblemException Refusal() =>
        Fail.Usage(UsageReason.TooComplex, $"The references and shared components in the answer come to more than {limit} characters of JSON (Aronia:Query:MaxExpandedSize).",
            "Ask for smaller pages, expand fewer references, or split the request.");
}
