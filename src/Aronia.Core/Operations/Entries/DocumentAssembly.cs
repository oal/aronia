using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Schema;
using Aronia.Serialization;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// The body of one entry's document in one locale, shared by published documents and draft documents (and the preview
/// stack's overlay, which builds draft documents): the invariant and variant values merged, brought to the model's shape,
/// keys of a newer model carried, computed values, the stored model's shape, the title, reference ids, sort keys and the
/// serialized document. Callers decide the locales, routes, alternates, publish and update times, status and tombstones.
/// </summary>
internal static class DocumentAssembly
{
    /// <summary>
    /// An entry's values in one locale: <see cref="Upgraded"/> in this model's shape (read-only, what a route is computed
    /// from), and <see cref="Fields"/> with a newer model's keys carried beside them, which <see cref="Publish"/> and
    /// <see cref="Draft"/> add computed values and the stored shape to. A draft of a type with computed values has
    /// <see cref="Fields"/> of its own, so a route read before the draft is built is never changed by it; another document
    /// without newer keys shares the one upgraded object (no extra copy).
    /// </summary>
    internal readonly record struct Values(JsonObject Upgraded, JsonObject Fields, bool CarriesUnknown);

    /// <summary>
    /// The system fields a caller decides for a document: its publish version and times, status, route and alternates.
    /// <see cref="Version"/>, <see cref="PublishedAt"/> and <see cref="FirstPublishedAt"/> are required for a published
    /// document; a draft document of a part never published passes null for all three and writes them as null.
    /// </summary>
    internal readonly record struct Sys(
        Guid? Version,
        EntryStatus Status,
        string? Url,
        Dictionary<string, string>? Alternates,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? PublishedAt,
        DateTimeOffset? FirstPublishedAt);

    /// <summary>The stored body of a document: its JSON, references, sort keys, title and whether newer fields were carried.</summary>
    internal readonly record struct Body(string DocumentJson, IReadOnlyList<Guid> RefIds, string? SortKeysJson, string? Title, bool CarriesUnknown);

    /// <summary>An entry's values in one locale as a published document has them, or as a draft in a layer has them.</summary>
    public static Values Merge(LoadedEntry entry, string locale, bool draft) =>
        MergeValues(entry.Type, draft ? entry.RawCurrent(locale) : Publishing.PublishedValues(entry, locale), draft);

    /// <summary><see cref="Merge"/> of <see cref="Publishing.PublishedValues"/> read earlier, which it takes the values out of.</summary>
    public static Values MergePublished(ContentTypeSchema type, JsonObject stored) => MergeValues(type, stored, draft: false);

    private static Values MergeValues(ContentTypeSchema type, JsonObject raw, bool draft)
    {
        var carriesUnknown = raw.Any(p => type.IsUnknownKey(p.Key));
        var upgraded = type.UpgradeTaking(raw);
        var fields = carriesUnknown ? type.Invariant.Carry(upgraded, raw)
            : draft && type.Computed.Count > 0 ? (JsonObject)upgraded.DeepClone()
            : upgraded;
        return new(upgraded, fields, carriesUnknown);
    }

    /// <summary>
    /// A published document's body, serialized as published documents are. <paramref name="sys"/> must have a
    /// <see cref="Sys.Version"/>, <see cref="Sys.PublishedAt"/> and <see cref="Sys.FirstPublishedAt"/>. <paramref name="targets"/> are the
    /// entries the values refer to, when the caller has looked already.
    /// </summary>
    public static Body Publish(OperationContext ctx, LoadedEntry entry, DocumentKey key, Values values, Sys sys,
        IReadOnlyDictionary<DocumentKey, JsonObject?>? computed, IReadOnlyList<Guid>? targets = null)
    {
        if (sys.Version is null || sys.PublishedAt is null || sys.FirstPublishedAt is null)
        {
            throw new ArgumentException("A published document requires a version and both publish times.", nameof(sys));
        }
        return Build(ctx, entry, key, values, sys, draft: false, computed, targets);
    }

    /// <summary>
    /// A draft document's body, serialized as draft documents are; one for a part never published has no version or
    /// publish times, so all three may be null.
    /// </summary>
    public static Body Draft(OperationContext ctx, LoadedEntry entry, DocumentKey key, Values values, Sys sys) =>
        Build(ctx, entry, key, values, sys, draft: true, computed: null);

    private static Body Build(OperationContext ctx, LoadedEntry entry, DocumentKey key, Values values, Sys sys, bool draft,
        IReadOnlyDictionary<DocumentKey, JsonObject?>? computed, IReadOnlyList<Guid>? targets = null)
    {
        var type = entry.Type;
        var fields = values.Fields;
        if (type.Computed.Count > 0)
        {
            if (draft)
            {
                ComputedValues.AddDraft(ctx.Registry, type, fields);
            }
            else
            {
                ComputedValues.Set(type, fields, computed is not null && computed.TryGetValue(key, out var known) ? known
                    : ctx.Uncomputed is { } uncomputed ? uncomputed.Project(ctx, type, fields, entry.Entry.Id)
                    : ComputedValues.Projected(ctx.Registry, type, fields, entry.Entry.Id, key.Locale));
            }
        }
        var (schema, model, storedFields) = StoredShape(ctx, type, fields);
        fields = storedFields;
        var title = EntryLoader.Title(model, fields);
        var document = new PublishedEntry
        {
            Id = entry.Entry.Id,
            Type = entry.Entry.Type,
            Locale = key.Locale,
            Sys = new PublishedSys
            {
                Site = entry.Entry.SiteId,
                Version = sys.Version ?? Guid.Empty,
                Status = sys.Status,
                Title = title,
                Url = sys.Url,
                Alternates = sys.Alternates ?? [],
                CreatedAt = entry.Entry.CreatedAt,
                UpdatedAt = sys.UpdatedAt,
                PublishedAt = sys.PublishedAt ?? default,
                FirstPublishedAt = sys.FirstPublishedAt ?? default,
                Parent = type.IsPage ? entry.CurrentParent : null,
                RequestedLocale = key.Locale,
            },
            Fields = fields,
        };
        // The applied model may keep references this one doesn't know, so what was found with this one goes only for it.
        var refIds = targets is not null && !ctx.View.IsOlder ? targets : ValueWalker.References(schema, model, fields).Select(r => r.Target).Distinct().ToList();
        return new Body(Serialize(document, draft, unpublished: sys.Version is null), refIds,
            DocumentSortKeys.ToJson(ctx.View.IsOlder ? ctx.View.StoredSchema : ctx.Schema, ctx.View.StoredSchema, model.Key, fields, title, key.Locale),
            title, values.CarriesUnknown);
    }

    private static string Serialize(PublishedEntry document, bool draft, bool unpublished)
    {
        if (!draft)
        {
            return JsonSerializer.Serialize(document, AroniaJson.Context.PublishedEntry);
        }
        // As the JsonNode tree's ToJsonString() wrote it: PublishedEntry's names and order, with the default encoder.
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(document.Fields.Count * 64 + 256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", document.Id);
            writer.WriteString("type", document.Type);
            writer.WriteString("locale", document.Locale);
            writer.WritePropertyName("sys");
            WriteSys(writer, document.Sys, unpublished);
            writer.WritePropertyName("fields");
            document.Fields.WriteTo(writer);
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteSys(Utf8JsonWriter writer, PublishedSys sys, bool unpublished)
    {
        writer.WriteStartObject();
        writer.WriteString("site", sys.Site);
        if (unpublished)
        {
            writer.WriteNull("version");
        }
        else
        {
            writer.WriteString("version", sys.Version);
        }
        writer.WriteString("status", StatusText(sys.Status));
        writer.WriteString("title", sys.Title);
        writer.WriteString("url", sys.Url);
        writer.WriteStartObject("alternates");
        foreach (var (locale, url) in sys.Alternates)
        {
            writer.WriteString(locale, url);
        }
        writer.WriteEndObject();
        writer.WriteString("createdAt", FieldJson.FormatInstant(sys.CreatedAt));
        writer.WriteString("updatedAt", FieldJson.FormatInstant(sys.UpdatedAt));
        if (unpublished)
        {
            // A draft document of a part that was never published has no version and no publish times.
            writer.WriteNull("publishedAt");
            writer.WriteNull("firstPublishedAt");
        }
        else
        {
            writer.WriteString("publishedAt", FieldJson.FormatInstant(sys.PublishedAt));
            writer.WriteString("firstPublishedAt", FieldJson.FormatInstant(sys.FirstPublishedAt));
        }
        if (sys.Parent is { } parent)
        {
            writer.WriteString("parent", parent);
        }
        else
        {
            writer.WriteNull("parent");
        }
        writer.WriteString("requestedLocale", sys.RequestedLocale);
        writer.WriteEndObject();
    }

    private static string StatusText(EntryStatus status) => status switch
    {
        EntryStatus.Unpublished => "unpublished",
        EntryStatus.Published => "published",
        EntryStatus.Changed => "changed",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    /// <summary>
    /// Values for a derived document in the shape they are stored in: the host's model's, or on a host on an older model,
    /// the applied model's keys (<see cref="ContentSchema.Upgrade"/>, with computed values taken from the older shape).
    /// </summary>
    private static (ContentSchema Schema, ContentTypeSchema Type, JsonObject Fields) StoredShape(OperationContext ctx, ContentTypeSchema type, JsonObject fields)
    {
        if (!ctx.View.IsOlder || ctx.View.StoredSchema.FindType(type.Key) is not { } stored)
        {
            return (ctx.Schema, type, fields);
        }
        var result = stored.Upgrade(fields);
        foreach (var computed in stored.Computed)
        {
            result[computed.Key] = computed.TryRead(fields, out var value) ? value?.DeepClone() : null;
        }
        return (ctx.View.StoredSchema, stored, result);
    }
}
