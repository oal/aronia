using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Query;

/// <summary>
/// What a request asks of the engine, estimated before anything is read (docs/spec/06-api.md#the-cost-budget). A query costs
/// the entries it may return times what each expands, and a fixed weight for work that doesn't follow the page size (a count,
/// a search, a tree's walk). REST, a batch and GraphQL are held to the same <see cref="QueryOptions.CostBudget"/>: a single
/// read by itself, a batch and a GraphQL operation by the sum of theirs, before the first runs.
/// </summary>
public static class QueryCost
{
    /// <summary>
    /// What a count costs (<c>counts</c>, and a listing's <c>count=exact</c> or <c>totalCount</c>): it reads every entry its filter
    /// matches, and how many that is isn't known before it runs. As much as four of the largest pages, so a page's own reads have room for several counts beside them, and a
    /// request of nothing but counts is refused at ten.
    /// </summary>
    public const int Count = 2_000;

    /// <summary>What a search costs beside its page: it ranks up to a thousand matches however few it returns.</summary>
    public const int Search = 1_000;

    /// <summary>What a search's total costs (a search's <c>count=exact</c>, or GraphQL's <c>totalCount</c> or <c>totalKind</c>): full text may read the match again.</summary>
    public const int SearchCount = 1_000;

    /// <summary>What a page of a tree costs beside its items: the walk may step over pages hidden from the reader (<see cref="QueryOptions.TreeBudget"/>).</summary>
    public const int Tree = 500;

    /// <summary>What skipping entries costs: a tenth of the offset, so 1 000 at the default <see cref="QueryOptions.MaxOffset"/>.</summary>
    public static int Offset(int? offset) => offset is { } n && n > 0 ? n / 10 : 0;

    /// <summary>What a list counts as: its length isn't known before it is read.</summary>
    private const int ListWeight = 10;

    /// <summary>A query's cost: <paramref name="items"/> entries of <paramref name="types"/> with a selection (checked or not), and a fixed weight.</summary>
    public static long Of(ContentSchema schema, Selection selection, IReadOnlyList<ContentTypeSchema> types, int items, int weight = 0) =>
        selection.Depth == 0 ? weight + items : weight + (items * new Estimate(schema).Entry(selection, types, 0));

    /// <summary>The page size a request is charged for: what it asks for within what the engine gives.</summary>
    public static int PageSize(QueryOptions options, int? limit) =>
        limit is { } n && n > 0 ? Math.Min(n, options.MaxLimit) : options.DefaultLimit;

    /// <summary>The refusal of a request whose parts cost more than the budget together, or null when they fit.</summary>
    public static ProblemException? Over(QueryOptions options, IReadOnlyList<(string Name, long Cost)> parts)
    {
        var total = parts.Sum(p => p.Cost);
        if (total <= options.CostBudget)
        {
            return null;
        }
        var each = parts.Count > 1 ? $" ({string.Join(", ", parts.Select(p => $"{p.Name}: {p.Cost}"))})" : "";
        return Fail.Usage(UsageReason.TooComplex, $"The request would cost {total}, over the budget of {options.CostBudget}{each} (Aronia:Query:CostBudget).",
            "Ask for smaller pages, expand fewer references, count less, or split the request.");
    }

    /// <summary>One estimate. What a component type's fragment costs is worked out once, however often a selection repeats it.</summary>
    private sealed class Estimate(ContentSchema schema)
    {
        /// <summary>High enough to be over any budget, low enough that sums of page sizes times it fit in a long.</summary>
        private const long Most = int.MaxValue;

        private readonly Dictionary<(Selection Selection, IFieldSet Set, int Depth, bool InList), long> _known = [];

        /// <summary>What an entry of the dearest of the types costs: 1, and what it expands.</summary>
        public long Entry(Selection selection, IReadOnlyList<ContentTypeSchema> types, int depth)
        {
            // The engine refuses deeper expansions, whatever they would cost.
            if (selection.Depth == 0 || depth > SelectParser.MaxDepth)
            {
                return 1;
            }
            long most = 1;
            foreach (var type in types.Count > 0 ? types : schema.Types.Where(t => t.CanBeEntry))
            {
                most = Math.Max(most, 1 + (selection.Fragments.Count == 0 ? Inside(selection, type, depth, false) : Fields(selection.ForEntryType(type.Key), type, depth, false)));
            }
            return Math.Min(most, Most);
        }

        private long Inside(Selection selection, IFieldSet set, int depth, bool inList)
        {
            if (selection.Depth == 0)
            {
                return 0;
            }
            var key = (selection, set, depth, inList);
            if (!_known.TryGetValue(key, out var cost))
            {
                _known[key] = cost = Fields(selection, set, depth, inList);
            }
            return cost;
        }

        /// <summary>
        /// What the fields of one document, object or component expand. Lists of components and objects inside one another belong to
        /// one stored document, so together they count as one list (<paramref name="inList"/>); a list of references always counts.
        /// </summary>
        private long Fields(Selection selection, IFieldSet set, int depth, bool inList)
        {
            long cost = 0;
            foreach (var (name, field) in selection.Fields)
            {
                if ((set.FindField(name) ?? (set as ContentTypeSchema)?.FindByAlias(name)) is { } schemaField)
                {
                    cost = Math.Min(Most, cost + Field(field, schemaField, depth, inList));
                }
            }
            return cost;
        }

        private long Field(FieldSelection field, FieldSchema schemaField, int depth, bool inList)
        {
            switch (schemaField.Kind)
            {
                case FieldKind.Ref or FieldKind.Refs or FieldKind.Asset or FieldKind.Link when field.Expand is { } expand:
                    return (schemaField.IsList ? ListWeight : 1) * Entry(expand, [.. schemaField.Targets.Select(schema.FindType).OfType<ContentTypeSchema>()], depth + 1);
                case FieldKind.Object or FieldKind.Objects when schemaField.Object is { } type && (field.Nested ?? field.Expand) is { } inner:
                {
                    var list = schemaField.IsList && !inList;
                    return (list ? ListWeight : 1) * Inside(inner, type, depth, inList || list);
                }
                case FieldKind.Component or FieldKind.Components or FieldKind.RichText when schemaField.Components.Count > 0 && (field.Nested ?? field.Expand) is { Depth: > 0 } inner:
                {
                    var list = !inList && schemaField.Kind != FieldKind.Component;
                    long most = 0;
                    foreach (var component in schemaField.Components.Select(schema.FindType).OfType<ContentTypeSchema>())
                    {
                        most = Math.Max(most, Inside(inner.ForComponent(component.Key), component, depth, inList || list));
                    }
                    return (list ? ListWeight : 1) * most;
                }
                default:
                    return 0;
            }
        }
    }
}
