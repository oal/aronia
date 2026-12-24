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
    /// <summary>How many versions are held in memory at once: an entry can be used by any number of others, each of them megabytes.</summary>
    private const int BatchSize = 25;

    /// <summary>
    /// The rows with <see cref="ReferenceRow.Required"/> as the model has it now, in the same order. Nothing is read, but for the values that
    /// hold the rows whose path doesn't settle it (<see cref="ValueWalker.IsRequiredAt"/>): each version or draft once, however many of the
    /// rows it holds, so ask for all the rows a check needs together. The rows say their <see cref="ReferenceRow.FromType"/>.
    /// </summary>
    public static async ValueTask<IReadOnlyList<ReferenceRow>> AsNowAsync(OperationContext ctx, IReadOnlyList<ReferenceRow> rows, CancellationToken ct)
    {
        // A host on an older model than the applied one: hosts on both read the content now, so what either requires stays live.
        ContentSchema[] schemas = ctx.View.IsOlder ? [ctx.Schema, ctx.View.StoredSchema] : [ctx.Schema];
        var result = new ReferenceRow[rows.Count];
        var open = new List<int>();
        var byPath = new Dictionary<(ContentSchema Schema, string Type, string Path), bool?>();
        for (var i = 0; i < rows.Count; i++)
        {
            result[i] = rows[i];
            if (!DependsOnField(rows[i]))
            {
                continue;
            }
            var said = schemas.Select(s => ByPath(s, rows[i])).ToList();
            if (said.Contains(true) || !said.Contains(null))
            {
                result[i] = rows[i] with { Required = said.Contains(true) };
            }
            else
            {
                open.Add(i);
            }
        }

        // The rows left, by the version or draft that holds them.
        foreach (var batch in open.Where(i => !rows[i].Draft).GroupBy(i => rows[i].FromVersionId!.Value).Chunk(BatchSize))
        {
            var held = batch.ToDictionary(b => b.Key);
            foreach (var version in await ctx.Content.GetVersionsAsync(held.Keys, ct).ConfigureAwait(false))
            {
                Settle(held[version.Id], version.Data, version.SchemaHash);
            }
        }
        foreach (var batch in open.Where(i => rows[i].Draft).GroupBy(i => rows[i].FromEntryId).Chunk(BatchSize))
        {
            var inputs = await ctx.Content.GetEntryInputsAsync([.. batch.Select(b => b.Key)], ct).ConfigureAwait(false);
            foreach (var held in batch.SelectMany(b => b).GroupBy(i => (rows[i].FromEntryId, rows[i].FromLocale, rows[i].FromChangesetId)))
            {
                if (inputs.GetValueOrDefault(held.Key.FromEntryId)?.Drafts.FirstOrDefault(d => d.Locale == held.Key.FromLocale && d.ChangesetId == held.Key.FromChangesetId) is { } draft)
                {
                    Settle(held, draft.Data, null);
                }
            }
        }
        return result;

        bool? ByPath(ContentSchema schema, ReferenceRow row)
        {
            if (row.FromType is not { } key || schema.FindTypeOrAlias(key) is not { } type)
            {
                // A model without the type doesn't say: the row does.
                return row.Required;
            }
            // Which item of a list a path goes through doesn't matter here, so a list's paths are looked up once.
            var path = WithoutItems(row.FieldPath);
            if (type.IsRedirect && path == "to")
            {
                // A redirect's target is required except when it is 410 (gone): what the stored values say, below.
                return null;
            }
            if (!byPath.TryGetValue((schema, key, path), out var required))
            {
                byPath[(schema, key, path)] = required = ValueWalker.IsRequiredAt(schema, type, path);
            }
            return required;
        }

        void Settle(IEnumerable<int> held, JsonObject stored, string? schemaHash)
        {
            var items = new Dictionary<JsonNode, Dictionary<string, JsonObject>>();
            // Every row is of the one entry, so of one type.
            var values = new Dictionary<ContentSchema, JsonObject>();
            foreach (var i in held)
            {
                result[i] = rows[i] with { Required = schemas.Any(s => ByPath(s, rows[i]) ?? InValues(s, rows[i])) };
            }

            bool InValues(ContentSchema schema, ReferenceRow row)
            {
                var type = schema.FindTypeOrAlias(row.FromType!)!;
                if (!values.TryGetValue(schema, out var current))
                {
                    values[schema] = current = schemaHash is null ? stored : schema.History.Rekey(type, stored, schemaHash);
                }
                if (type.IsRedirect && WithoutItems(row.FieldPath) == "to")
                {
                    return RedirectRules.TargetRequired(type.Upgrade(current));
                }
                return ValueWalker.IsRequiredIn(schema, type, current, schemaHash, row.FieldPath, items);
            }
        }
    }

    /// <summary>A shared component is always required, and a link in rich text never is, whatever the model says of the field.</summary>
    private static bool DependsOnField(ReferenceRow row) => row.Kind is not ("component" or "richTextLink");

    /// <summary><c>sections[k:7Hq2].headline</c> as <c>sections.headline</c>.</summary>
    private static string WithoutItems(string path) =>
        path.Contains('[', StringComparison.Ordinal) ? string.Join('.', path.Split('.').Select(s => s.Split('[')[0])) : path;
}
