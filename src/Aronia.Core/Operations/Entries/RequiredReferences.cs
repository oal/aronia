using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Whether references are required by the model as it is now. A row of the reference index says so as of when its version or draft was
/// written, and a model change since (a field retired or made writable again, or made required) writes no rows: what a rule or an answer
/// goes by is worked out here, when the rows are read. Only what stops being live, narrows its readers or is asked about reads them, so
/// retiring a field on a large site costs nothing, and nor does a publish that does none of that
/// (docs/spec/05-storage.md).
/// </summary>
internal static class RequiredReferences
{
    /// <summary>How many versions are read at once: an entry can be used by any number of others.</summary>
    private const int BatchSize = 200;

    /// <summary>
    /// The rows with <see cref="ReferenceRow.Required"/> as the model has it now, in the same order. Nothing is read, but for the values that
    /// hold the rows whose path doesn't settle it: a field inside a component, whose type the path doesn't say, when some component type
    /// requires a field at that path. The rows say their <see cref="ReferenceRow.FromType"/>.
    /// </summary>
    public static async ValueTask<IReadOnlyList<ReferenceRow>> AsNowAsync(OperationContext ctx, IReadOnlyList<ReferenceRow> rows, CancellationToken ct)
    {
        var now = await ByAsync(ctx, ctx.Schema, rows, ct).ConfigureAwait(false);
        if (!ctx.View.IsOlder)
        {
            return now;
        }
        // Hosts on this model and on the applied one read the content now: what either requires stays live.
        var applied = await ByAsync(ctx, ctx.View.StoredSchema, rows, ct).ConfigureAwait(false);
        return [.. now.Zip(applied, (own, other) => own with { Required = own.Required || other.Required })];
    }

    private static async ValueTask<IReadOnlyList<ReferenceRow>> ByAsync(OperationContext ctx, ContentSchema schema, IReadOnlyList<ReferenceRow> rows, CancellationToken ct)
    {
        ContentTypeSchema? TypeOf(ReferenceRow row) => row.FromType is { } type ? schema.FindTypeOrAlias(type) : null;

        var result = new ReferenceRow[rows.Count];
        var open = new List<int>();
        for (var i = 0; i < rows.Count; i++)
        {
            result[i] = rows[i];
            if (!DependsOnField(rows[i]) || TypeOf(rows[i]) is not { } type)
            {
                continue;
            }
            if (ValueWalker.IsRequiredAt(schema, type, rows[i].FieldPath) is { } required)
            {
                result[i] = rows[i] with { Required = required };
            }
            else
            {
                open.Add(i);
            }
        }

        // The rows left, by the version or draft that holds them.
        foreach (var batch in open.Where(i => !rows[i].Draft).GroupBy(i => rows[i].FromVersionId!.Value).Chunk(BatchSize))
        {
            var versions = (await ctx.Content.GetVersionsAsync([.. batch.Select(b => b.Key)], ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
            foreach (var held in batch)
            {
                if (versions.TryGetValue(held.Key, out var version))
                {
                    var type = TypeOf(rows[held.First()])!;
                    Settle(type, held, schema.History.DropStale(type, version.Data, version.SchemaHash));
                }
            }
        }
        foreach (var batch in open.Where(i => rows[i].Draft).GroupBy(i => rows[i].FromEntryId).Chunk(BatchSize))
        {
            var inputs = await ctx.Content.GetEntryInputsAsync([.. batch.Select(b => b.Key)], ct).ConfigureAwait(false);
            foreach (var held in batch.SelectMany(b => b).GroupBy(i => (rows[i].FromEntryId, rows[i].FromLocale, rows[i].FromChangesetId)))
            {
                if (inputs.GetValueOrDefault(held.Key.FromEntryId)?.Drafts.FirstOrDefault(d => d.Locale == held.Key.FromLocale && d.ChangesetId == held.Key.FromChangesetId) is { } draft)
                {
                    Settle(TypeOf(rows[held.First()])!, held, draft.Data);
                }
            }
        }
        return result;

        void Settle(ContentTypeSchema type, IEnumerable<int> held, JsonObject data)
        {
            var now = ValueWalker.References(schema, type, type.Upgrade(data)).Where(r => r.Kind is not (ReferenceKind.Component or ReferenceKind.RichTextLink))
                .ToLookup(r => r.Target);
            foreach (var i in held)
            {
                // A row keeps its path under a renamed field's earlier key until the rename's contract step: then any of the target's counts.
                var found = now[rows[i].ToEntryId].Where(r => r.Path == rows[i].FieldPath).ToList();
                result[i] = rows[i] with { Required = (found.Count > 0 ? found : now[rows[i].ToEntryId]).Any(r => r.Required) };
            }
        }
    }

    /// <summary>A shared component is always required, and a link in rich text never is, whatever the model says of the field.</summary>
    private static bool DependsOnField(ReferenceRow row) => row.Kind is not ("component" or "richTextLink");
}
