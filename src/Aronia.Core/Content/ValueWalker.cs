using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Problems;
using Aronia.Json;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>
/// One field in a value tree: an entry's own field, or a field inside a component or plain object.
/// <see cref="Path"/> addresses it the way patches and the reference index do (<c>sections[k:7Hq2].headline</c>), and
/// <see cref="Pointer"/> as a JSON Pointer into the entry (<c>/fields/sections/0/fields/headline</c>).
/// </summary>
public sealed record FieldSite(FieldSchema Field, JsonObject Parent, string Pointer, string Path)
{
    /// <summary>The field whose value holds this one's (inside its object or component); null for the walked set's own.</summary>
    public FieldSite? Around { get; init; }

    /// <summary>Whether the field, or one around it, is retired: its value can't be written.</summary>
    public bool Retired { get; init; }

    /// <summary>Whether the field must have a value to publish: never inside a retired field (<see cref="FieldSchema.Required"/> says so of its own).</summary>
    public bool Required => Field.Required && !Retired;

    public JsonNode? Value => Parent[Field.Key];
}

/// <summary>A component in a value tree, with its pointer and path.</summary>
public sealed record ComponentSite(JsonObject Item, FieldSchema Field, string Pointer, string Path)
{
    public string? Key => Item["key"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    public bool IsShared => Item.ContainsKey("ref") || Item["sys"]?["ref"] is JsonValue;
}

/// <summary>
/// A reference found in a value tree. <see cref="Required"/> as the field it is in, and never inside a retired field: like the field's
/// own reference, it can't be pointed elsewhere. A shared component always is.
/// </summary>
public sealed record ReferenceOccurrence(Guid Target, string? TargetType, string Path, string Pointer, ReferenceKind Kind, bool Required)
{
    /// <summary>Whether the field holding the reference is marked <c>[RequiresTargetLanguage]</c>.</summary>
    public bool RequiresTargetLanguage { get; init; }
}

/// <summary>
/// Schema-driven traversal of field values: every field, including those inside components and plain objects. A
/// field's value is read when its children are visited, so a caller may replace it while walking.
/// </summary>
public static class ValueWalker
{
    public static IEnumerable<FieldSite> Fields(ContentSchema schema, IFieldSet set, JsonObject values, string pointer = "/fields", string path = "", FieldSite? around = null)
    {
        foreach (var field in set.Fields)
        {
            var fieldPointer = pointer + "/" + field.Key;
            var fieldPath = path.Length == 0 ? field.Key : path + "." + field.Key;
            var own = new FieldSite(field, values, fieldPointer, fieldPath) { Around = around, Retired = field.Retired || around is { Retired: true } };
            yield return own;

            switch (field.Kind)
            {
                case FieldKind.Objects when values[field.Key] is JsonArray objects && field.Object is { } itemSchema:
                    for (var i = 0; i < objects.Count; i++)
                    {
                        if (objects[i] is JsonObject item && item["fields"] is JsonObject itemFields)
                        {
                            foreach (var site in Fields(schema, itemSchema, itemFields, $"{fieldPointer}/{i}/fields", ItemPath(fieldPath, item, i), own))
                            {
                                yield return site;
                            }
                        }
                    }
                    break;
                case FieldKind.Object when values[field.Key] is JsonObject obj && field.Object is { } objectSchema:
                    foreach (var site in Fields(schema, objectSchema, obj, fieldPointer, fieldPath, own))
                    {
                        yield return site;
                    }
                    break;
                case FieldKind.Component when values[field.Key] is JsonObject item:
                    foreach (var site in ComponentFields(schema, item, fieldPointer, fieldPath, own))
                    {
                        yield return site;
                    }
                    break;
                case FieldKind.Components when values[field.Key] is JsonArray items:
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (items[i] is JsonObject item)
                        {
                            foreach (var site in ComponentFields(schema, item, $"{fieldPointer}/{i}", ItemPath(fieldPath, item, i), own))
                            {
                                yield return site;
                            }
                        }
                    }
                    break;
                case FieldKind.RichText when field.Components.Count > 0 && values[field.Key] is JsonObject doc:
                    foreach (var (attrs, at, index) in RichTextComponents(doc, fieldPointer))
                    {
                        foreach (var site in ComponentFields(schema, attrs, at, ItemPath(fieldPath, attrs, index), own))
                        {
                            yield return site;
                        }
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Every field and the object holding it, without the sites and path strings <see cref="Fields"/> builds: for
    /// callers that only read field kinds and values. Of a rich text that <paramref name="known"/> knows only its blocks are
    /// looked at.
    /// </summary>
    internal static IEnumerable<(FieldSchema Field, JsonObject Parent)> Values(ContentSchema schema, IFieldSet set, JsonObject values, RichTextBlocks? known = null)
    {
        foreach (var field in set.Fields)
        {
            yield return (field, values);
            switch (field.Kind)
            {
                case FieldKind.Objects when values[field.Key] is JsonArray objects && field.Object is { } itemSchema:
                    for (var i = 0; i < objects.Count; i++)
                    {
                        if (objects[i] is JsonObject item && item["fields"] is JsonObject itemFields)
                        {
                            foreach (var pair in Values(schema, itemSchema, itemFields, known))
                            {
                                yield return pair;
                            }
                        }
                    }
                    break;
                case FieldKind.Object when values[field.Key] is JsonObject obj && field.Object is { } objectSchema:
                    foreach (var pair in Values(schema, objectSchema, obj, known))
                    {
                        yield return pair;
                    }
                    break;
                case FieldKind.Component when values[field.Key] is JsonObject item:
                    foreach (var pair in ComponentValues(schema, item, known))
                    {
                        yield return pair;
                    }
                    break;
                case FieldKind.Components when values[field.Key] is JsonArray items:
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (items[i] is JsonObject item)
                        {
                            foreach (var pair in ComponentValues(schema, item, known))
                            {
                                yield return pair;
                            }
                        }
                    }
                    break;
                case FieldKind.RichText when field.Components.Count > 0 && values[field.Key] is JsonObject doc:
                    foreach (var attrs in RichTextComponents(doc, known))
                    {
                        foreach (var pair in ComponentValues(schema, attrs, known))
                        {
                            yield return pair;
                        }
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// The fields of <see cref="Values"/>, in its order, that hold something a read expands: a reference, an asset, a link, rich
    /// text or a component. Empty ones are left out, and so is rich text with nothing of the kind.
    /// Of a rich text that <paramref name="known"/> knows only its blocks are looked at. One list, as a page's values are listed on every read of it.
    /// </summary>
    internal static List<ExpandableField> Expandable(ContentSchema schema, IFieldSet set, JsonObject values, RichTextBlocks? known = null)
    {
        var found = new List<ExpandableField>();
        AddExpandable(schema, set, values, known, found);
        return found;
    }

    private static void AddExpandable(ContentSchema schema, IFieldSet set, JsonObject values, RichTextBlocks? known, List<ExpandableField> found)
    {
        var fields = set.Fields;
        for (var f = 0; f < fields.Count; f++)
        {
            var field = fields[f];
            if (field.Kind is not (FieldKind.Ref or FieldKind.Asset or FieldKind.Refs or FieldKind.Link or FieldKind.RichText or FieldKind.Object or FieldKind.Objects or
                FieldKind.Component or FieldKind.Components) || !values.TryGetPropertyValue(field.Key, out var value) || value is null)
            {
                continue;
            }
            switch (field.Kind)
            {
                case FieldKind.Ref or FieldKind.Asset or FieldKind.Refs or FieldKind.Link:
                    found.Add(new ExpandableField(field, values, null));
                    break;
                case FieldKind.Objects when value is JsonArray objects && field.Object is { } itemSchema:
                    for (var i = 0; i < objects.Count; i++)
                    {
                        if (objects[i] is JsonObject item && item["fields"] is JsonObject itemFields)
                        {
                            AddExpandable(schema, itemSchema, itemFields, known, found);
                        }
                    }
                    break;
                case FieldKind.Object when value is JsonObject obj && field.Object is { } objectSchema:
                    AddExpandable(schema, objectSchema, obj, known, found);
                    break;
                case FieldKind.Component when value is JsonObject item:
                    found.Add(new ExpandableField(field, values, null));
                    AddExpandableComponent(schema, item, known, found);
                    break;
                case FieldKind.Components when value is JsonArray { Count: > 0 } items:
                    found.Add(new ExpandableField(field, values, null));
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (items[i] is JsonObject item)
                        {
                            AddExpandableComponent(schema, item, known, found);
                        }
                    }
                    break;
                case FieldKind.RichText when value is JsonObject doc && RichTextParts.Of(doc, known) is { } parts:
                    found.Add(new ExpandableField(field, values, parts));
                    if (field.Components.Count > 0)
                    {
                        foreach (var attrs in parts.Components)
                        {
                            AddExpandableComponent(schema, attrs, known, found);
                        }
                    }
                    break;
            }
        }
    }

    private static void AddExpandableComponent(ContentSchema schema, JsonObject item, RichTextBlocks? known, List<ExpandableField> found)
    {
        if (item["fields"] is JsonObject fields && (string?)(item["componentType"] ?? item["type"]) is { } typeKey && schema.FindType(typeKey) is { } type)
        {
            AddExpandable(schema, type, fields, known, found);
        }
    }

    private static IEnumerable<(FieldSchema Field, JsonObject Parent)> ComponentValues(ContentSchema schema, JsonObject item, RichTextBlocks? known) =>
        item["fields"] is JsonObject fields && (string?)(item["componentType"] ?? item["type"]) is { } typeKey && schema.FindType(typeKey) is { } type
            ? Values(schema, type, fields, known)
            : [];

    /// <summary>
    /// The component nodes at the top level of a rich-text document: each node's <c>attrs</c> (<c>key</c>,
    /// <c>componentType</c>, <c>fields</c>), its pointer, and its position.
    /// </summary>
    public static IEnumerable<(JsonObject Attrs, string Pointer, int Index)> RichTextComponents(JsonObject doc, string pointer)
    {
        if (doc["content"] is JsonArray blocks)
        {
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is JsonObject node && (string?)node["type"] == "component" && node["attrs"] is JsonObject attrs)
                {
                    yield return (attrs, $"{pointer}/content/{i}/attrs", i);
                }
            }
        }
    }

    /// <summary>The <c>attrs</c> of the component nodes at the top level of a rich text, which is looked at in its blocks alone where <paramref name="known"/> knows them.</summary>
    internal static IEnumerable<JsonObject> RichTextComponents(JsonObject doc, RichTextBlocks? known) =>
        known?.Of(doc) is { } blocks
            // A block without a parent was taken out of the text: a component that isn't live.
            ? blocks.Where(b => b.Parent is not null && (string?)b["type"] == "component").Select(b => b["attrs"]).OfType<JsonObject>()
            : RichTextComponents(doc, "").Select(c => c.Attrs);

    /// <summary>One field as a field set, to walk its value alone.</summary>
    internal sealed class OneField(FieldSchema field) : IFieldSet
    {
        public IReadOnlyList<FieldSchema> Fields { get; } = [field];

        public FieldSchema? FindField(string key) => key == field.Key ? field : null;
    }

    /// <summary>Some fields of a set, in its order, to walk their values alone.</summary>
    internal sealed class SomeFields(IFieldSet set, IReadOnlyCollection<string> keys) : IFieldSet
    {
        public IReadOnlyList<FieldSchema> Fields { get; } = [.. set.Fields.Where(f => keys.Contains(f.Key))];

        public FieldSchema? FindField(string key) => keys.Contains(key) ? set.FindField(key) : null;
    }

    /// <summary>Every component in the tree, outermost first.</summary>
    public static IEnumerable<ComponentSite> Components(ContentSchema schema, IFieldSet set, JsonObject values, string pointer = "/fields") =>
        Fields(schema, set, values, pointer).SelectMany(ComponentsAt);

    /// <summary>The components a field holds itself, not those inside them.</summary>
    private static IEnumerable<ComponentSite> ComponentsAt(FieldSite site)
    {
        switch (site.Field.Kind)
        {
            case FieldKind.Component when site.Value is JsonObject item:
                yield return new ComponentSite(item, site.Field, site.Pointer, site.Path);
                break;
            case FieldKind.Components when site.Value is JsonArray items:
                for (var i = 0; i < items.Count; i++)
                {
                    if (items[i] is JsonObject item)
                    {
                        yield return new ComponentSite(item, site.Field, $"{site.Pointer}/{i}", ItemPath(site.Path, item, i));
                    }
                }
                break;
            case FieldKind.RichText when site.Field.Components.Count > 0 && site.Value is JsonObject doc:
                foreach (var (attrs, at, index) in RichTextComponents(doc, site.Pointer))
                {
                    yield return new ComponentSite(attrs, site.Field, at, ItemPath(site.Path, attrs, index));
                }
                break;
            case FieldKind.Objects when site.Value is JsonArray objects:
                // Items of a list of plain objects have keys like components, so they are keyed and checked the same way.
                for (var i = 0; i < objects.Count; i++)
                {
                    if (objects[i] is JsonObject item)
                    {
                        yield return new ComponentSite(item, site.Field, $"{site.Pointer}/{i}", ItemPath(site.Path, item, i));
                    }
                }
                break;
        }
    }

    /// <summary>Every reference in the tree: reference and asset fields, internal links, rich-text links and shared components.</summary>
    public static IEnumerable<ReferenceOccurrence> References(ContentSchema schema, IFieldSet set, JsonObject values, string pointer = "/fields")
    {
        return References(Fields(schema, set, values, pointer));
    }

    /// <summary>The references of <see cref="Fields"/>' sites, in the order <see cref="References(ContentSchema, IFieldSet, JsonObject, string)"/> has them: shared components last.</summary>
    internal static IEnumerable<ReferenceOccurrence> References(IEnumerable<FieldSite> sites)
    {
        var shared = new List<ReferenceOccurrence>();
        foreach (var site in sites)
        {
            foreach (var occurrence in FieldReferences(site))
            {
                yield return occurrence;
            }
            shared.AddRange(SharedComponents(site));
        }
        foreach (var occurrence in shared)
        {
            yield return occurrence;
        }
    }

    /// <summary>The references a field holds itself, as <see cref="References(ContentSchema, IFieldSet, JsonObject, string)"/> finds them: not those in the fields inside it.</summary>
    public static IEnumerable<ReferenceOccurrence> References(FieldSite site) => FieldReferences(site).Concat(SharedComponents(site));

    private static IEnumerable<ReferenceOccurrence> FieldReferences(FieldSite site)
    {
        var field = site.Field;
        switch (field.Kind)
        {
            case FieldKind.Ref or FieldKind.Asset when Target(site.Value) is { } target:
                yield return new ReferenceOccurrence(target.Id, target.Type, site.Path, site.Pointer,
                    field.Kind == FieldKind.Asset ? ReferenceKind.Asset : ReferenceKind.Ref, site.Required)
                {
                    RequiresTargetLanguage = field.RequiresTargetLanguage && !site.Retired,
                };
                break;
            case FieldKind.Refs when site.Value is JsonArray items:
                for (var i = 0; i < items.Count; i++)
                {
                    if (Target(items[i]) is { } item)
                    {
                        yield return new ReferenceOccurrence(item.Id, item.Type, site.Path, $"{site.Pointer}/{i}", ReferenceKind.Ref, site.Required)
                        {
                            RequiresTargetLanguage = field.RequiresTargetLanguage && !site.Retired,
                        };
                    }
                }
                break;
            case FieldKind.Link when site.Value is JsonObject link && (string?)link["kind"] == "internal" && Target(link["ref"]) is { } linked:
                yield return new ReferenceOccurrence(linked.Id, linked.Type, site.Path, site.Pointer + "/ref", ReferenceKind.Link, site.Required);
                break;
            case FieldKind.RichText when site.Value is JsonObject doc:
                foreach (var (node, at) in RichTextLinks(doc, site.Pointer))
                {
                    if (Target(node) is { } richTarget)
                    {
                        yield return new ReferenceOccurrence(richTarget.Id, richTarget.Type, site.Path, at, ReferenceKind.RichTextLink, false);
                    }
                }
                break;
        }
    }

    private static IEnumerable<ReferenceOccurrence> SharedComponents(FieldSite site)
    {
        foreach (var component in ComponentsAt(site))
        {
            var shared = component.Item["ref"] ?? component.Item["sys"]?["ref"];
            if (shared is JsonValue value && value.GetValueKind() == JsonValueKind.String && Guid.TryParse(value.GetValue<string>(), out var id))
            {
                // A shared component is part of the entry, so it is always required.
                yield return new ReferenceOccurrence(id, (string?)(component.Item["componentType"] ?? component.Item["type"]), component.Path, component.Pointer, ReferenceKind.Component, true);
            }
        }
    }

    /// <summary>
    /// Whether the field at a <see cref="FieldSite.Path"/> is required (<see cref="FieldSite.Required"/>), told from the path alone; false when
    /// the schema has no such field. Null when a field that can be at it is required but the path doesn't settle which one is: it doesn't
    /// name the types of the components it goes through, nor whether a key that is one field's now and was another's of the same
    /// set was written as the one or the other. Then the value says (<see cref="IsRequiredIn"/>).
    /// </summary>
    public static bool? IsRequiredAt(ContentSchema schema, IFieldSet set, string path)
    {
        // Every set the path can be in so far: one, until it goes through a component.
        HashSet<IFieldSet> sets = [set];
        var certain = true;
        var segments = path.Split('.');
        for (var i = 0; i < segments.Length; i++)
        {
            var (key, _) = Segment(segments[i]);
            var fields = new List<FieldSchema>();
            foreach (var each in sets)
            {
                var readers = each.Fields.Where(f => f.VersionKeys.Contains(key)).ToList();
                certain &= readers.Count < 2;
                fields.AddRange(readers.Where(f => !f.Retired));
            }
            if (i == segments.Length - 1)
            {
                return !fields.Any(f => f.Required) ? false : certain ? true : null;
            }
            sets = [];
            foreach (var field in fields)
            {
                switch (field.Kind)
                {
                    case FieldKind.Object or FieldKind.Objects when field.Object is { } inner:
                        sets.Add(inner);
                        break;
                    case FieldKind.Component or FieldKind.Components or FieldKind.RichText:
                        // Any type, not only those the field allows: a value it no longer allows stays stored.
                        certain = false;
                        sets.UnionWith(schema.Types.Where(t => t.IsComponent));
                        break;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Whether a field that reads the value at a path of the reference index is required, told from the stored values that hold it: a draft's, or
    /// a version's under the keys their fields have now (<see cref="SchemaHistory.Rekey(ContentTypeSchema, JsonObject, string)"/>), where a path that names
    /// a key which went to another field since is the field's it was. <paramref name="schemaHash"/> is the version's manifest, null for a draft. True when no
    /// value is found there, unless what was is of a field that is gone: a doubt keeps a target live.
    /// </summary>
    /// <param name="items">The lists' items by key, kept between the paths of the same values, so a long list is gone through once.</param>
    public static bool IsRequiredIn(ContentSchema schema, ContentTypeSchema type, JsonObject stored, string? schemaHash, string path,
        Dictionary<JsonNode, Dictionary<string, JsonObject>> items)
    {
        List<(IFieldSet Set, JsonObject Values)> holders = [(type, stored)];
        var segments = path.Split('.');
        for (var i = 0; i < segments.Length; i++)
        {
            var (key, item) = Segment(segments[i]);
            var (found, lost) = (false, false);
            var next = new List<(IFieldSet, JsonObject)>();
            foreach (var (set, values) in holders)
            {
                found |= schemaHash is not null && schema.History.IsDropped(set, key, schemaHash);
                foreach (var field in set.Fields.Where(f => f.VersionKeys.Contains(key)))
                {
                    // The row may name the field's current key where the values have an earlier one, but a value that is there is the one meant.
                    if (field.StoredKey(values) is not { } from || (from != key && values.ContainsKey(key)))
                    {
                        continue;
                    }
                    found = true;
                    if (field.Retired)
                    {
                        continue;
                    }
                    if (i == segments.Length - 1)
                    {
                        if (field.Required)
                        {
                            return true;
                        }
                    }
                    else if (Item(field, values[from], item) is not { } holder)
                    {
                        lost = true;
                    }
                    else
                    {
                        next.AddRange(Fields(field, holder));
                    }
                }
            }
            if (!found || (lost && next.Count == 0))
            {
                return true;
            }
            holders = next;
            if (holders.Count == 0)
            {
                return false;
            }
        }
        return false;

        JsonObject? Item(FieldSchema field, JsonNode? value, string? item) =>
            item is null ? value as JsonObject : value is null ? null : Items(field, value).GetValueOrDefault(item);

        IEnumerable<(IFieldSet, JsonObject)> Fields(FieldSchema field, JsonObject holder) => field.Kind switch
        {
            FieldKind.Object when field.Object is { } plain => [(plain, holder)],
            FieldKind.Objects when field.Object is { } plain && holder["fields"] is JsonObject fields => [(plain, fields)],
            // A new component type may have taken a renamed one's earlier key: either may be the one meant.
            FieldKind.Component or FieldKind.Components or FieldKind.RichText when holder["fields"] is JsonObject fields &&
                (string?)(holder["componentType"] ?? holder["type"]) is { } typeKey =>
                schema.Types.Where(t => t.IsComponent && (t == schema.FindTypeOrAlias(typeKey) || t.RenamedFrom.Contains(typeKey))).Select(t => ((IFieldSet)t, fields)),
            _ => [],
        };

        Dictionary<string, JsonObject> Items(FieldSchema field, JsonNode value)
        {
            if (!items.TryGetValue(value, out var byKey))
            {
                items[value] = byKey = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                var each = value switch
                {
                    JsonArray list => list.Select((node, index) => (Item: node as JsonObject, index)),
                    JsonObject doc when field.Kind == FieldKind.RichText => RichTextComponents(doc, "").Select(c => (Item: (JsonObject?)c.Attrs, c.Index)),
                    _ => [],
                };
                foreach (var (node, index) in each)
                {
                    if (node is not null)
                    {
                        byKey[Segment(ItemPath("", node, index)).Item!] = node;
                    }
                }
            }
            return byKey;
        }
    }

    /// <summary>A path segment's field key, and what is in its brackets: the list item it goes on in.</summary>
    private static (string Key, string? Item) Segment(string segment)
    {
        var bracket = segment.IndexOf('[', StringComparison.Ordinal);
        return bracket < 0 ? (segment, null) : (segment[..bracket], segment[(bracket + 1)..^1]);
    }

    /// <summary>Every internal link's <c>ref</c> object in a rich-text document, with its pointer.</summary>
    public static IEnumerable<(JsonObject Ref, string Pointer)> RichTextLinks(JsonObject doc, string pointer)
    {
        if (doc["content"] is not JsonArray content)
        {
            yield break;
        }
        // The path is kept as indexes, so a pointer is only built when a link is found.
        var path = new List<int>();
        foreach (var found in Links(content, pointer, path))
        {
            yield return found;
        }
    }

    private static IEnumerable<(JsonObject Ref, string Pointer)> Links(JsonArray content, string pointer, List<int> path)
    {
        for (var i = 0; i < content.Count; i++)
        {
            if (content[i] is not JsonObject node)
            {
                continue;
            }
            if (node["marks"] is JsonArray marks)
            {
                for (var m = 0; m < marks.Count; m++)
                {
                    if (marks[m] is JsonObject mark && (string?)mark["type"] == "link" &&
                        mark["attrs"] is JsonObject attrs && (string?)attrs["kind"] == "internal" && attrs["ref"] is JsonObject reference)
                    {
                        var where = new System.Text.StringBuilder(pointer);
                        foreach (var step in path)
                        {
                            where.Append("/content/").Append(step);
                        }
                        where.Append("/content/").Append(i).Append("/marks/").Append(m).Append("/attrs/ref");
                        yield return (reference, where.ToString());
                    }
                }
            }
            if (node["content"] is JsonArray inner)
            {
                path.Add(i);
                foreach (var found in Links(inner, pointer, path))
                {
                    yield return found;
                }
                path.RemoveAt(path.Count - 1);
            }
        }
    }

    /// <summary>
    /// Every internal link's <c>ref</c> in a rich-text document, in no particular order and without where it is: one list, no
    /// path strings and no nested iterators, for callers that only collect or rewrite the references (a document can be
    /// thousands of nodes, and is read on every page). <see cref="RichTextLinks"/> gives their pointers.
    /// </summary>
    public static List<JsonObject> RichTextLinkRefs(JsonObject doc) => [.. RichTextLinkMarks(doc).Select(m => m.Ref)];

    /// <summary>
    /// Every internal rich-text link's attrs and its <c>ref</c> in a rich-text document, in no particular order and without
    /// where it is: one list, no path strings and no nested iterators, for callers that rewrite the link's address.
    /// </summary>
    public static List<(JsonObject Attrs, JsonObject Ref)> RichTextLinkMarks(JsonObject doc) => RichTextLinkMarks(doc, null);

    /// <summary>The same, looked for in the document's blocks alone where <paramref name="known"/> knows them.</summary>
    internal static List<(JsonObject Attrs, JsonObject Ref)> RichTextLinkMarks(JsonObject doc, RichTextBlocks? known)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return RichTextParts.Of(doc, known)?.Links ?? [];
    }

    /// <summary>The path of a list item: by key (<c>sections[k:7Hq2]</c>), or by position for a component without one yet.</summary>
    public static string ItemPath(string listPath, JsonObject item, int index) =>
        item["key"] is JsonValue key && key.GetValueKind() == JsonValueKind.String ? $"{listPath}[k:{key.GetValue<string>()}]" : $"{listPath}[{index}]";

    /// <summary>The fields of an embedded component: one in a list (its type in <c>type</c>) or a rich-text node's attrs (<c>componentType</c>).</summary>
    private static IEnumerable<FieldSite> ComponentFields(ContentSchema schema, JsonObject item, string pointer, string path, FieldSite around) =>
        item["fields"] is JsonObject fields && (string?)(item["componentType"] ?? item["type"]) is { } typeKey && schema.FindType(typeKey) is { } type
            ? Fields(schema, type, fields, pointer + "/fields", path, around)
            : [];

    private static (Guid Id, string? Type)? Target(JsonNode? node) =>
        node is JsonObject obj && obj["id"] is JsonValue id && id.GetValueKind() == JsonValueKind.String && Guid.TryParse(id.GetValue<string>(), out var guid)
            ? (guid, (string?)obj["type"])
            : null;
}

/// <summary>A field that holds something a read expands, the object holding it, and for rich text what was found in it.</summary>
internal readonly record struct ExpandableField(FieldSchema Field, JsonObject Parent, RichTextParts? Text);

/// <summary>What a rich-text document holds that a read expands.</summary>
internal sealed class RichTextParts
{
    /// <summary>Every internal link's attrs and its <c>ref</c>, in no particular order.</summary>
    public List<(JsonObject Attrs, JsonObject Ref)> Links { get; } = [];

    /// <summary>The attrs of each component node at the top level, in the document's order.</summary>
    public List<JsonObject> Components { get; } = [];

    /// <summary>
    /// Finds them; null when there are none. Of a document that <paramref name="known"/> knows only its blocks are looked into. Of any
    /// other each block's text is read first: a parsed document's node gets its dictionary when something first looks inside it, so a
    /// block with nothing to expand is left as it is.
    /// </summary>
    public static RichTextParts? Of(JsonObject doc, RichTextBlocks? known = null)
    {
        var parts = new RichTextParts();
        var later = new Stack<JsonArray>();
        if (known?.Of(doc) is { } blocks)
        {
            for (var i = 0; i < blocks.Count; i++)
            {
                // A block without a parent was taken out of the text: a component that isn't live.
                if (blocks[i].Parent is not null)
                {
                    parts.Add(blocks[i], later);
                }
            }
        }
        else if (doc["content"] is JsonArray { Count: > 0 } all)
        {
            using var written = new WrittenJson();
            // By index: a foreach over a JsonArray boxes its enumerator.
            for (var i = 0; i < all.Count; i++)
            {
                if (all[i] is not JsonObject block)
                {
                    continue;
                }
                written.Write(block);
                if (!RichTextBlocks.HasNothingToExpand(written.Bytes))
                {
                    parts.Add(block, later);
                }
            }
        }
        while (later.TryPop(out var content))
        {
            for (var i = 0; i < content.Count; i++)
            {
                if (content[i] is JsonObject node)
                {
                    parts.AddLinks(node, later);
                }
            }
        }
        return parts.Links.Count > 0 || parts.Components.Count > 0 ? parts : null;
    }

    /// <summary>Adds what a block at the top level holds.</summary>
    private void Add(JsonObject block, Stack<JsonArray> later)
    {
        if ((string?)block["type"] == "component" && block["attrs"] is JsonObject attrs)
        {
            Components.Add(attrs);
        }
        AddLinks(block, later);
    }

    /// <summary>Adds the links a node is marked with, and leaves its content for later.</summary>
    private void AddLinks(JsonObject node, Stack<JsonArray> later)
    {
        if (node["marks"] is JsonArray marks)
        {
            for (var i = 0; i < marks.Count; i++)
            {
                if (marks[i] is JsonObject mark && (string?)mark["type"] == "link" &&
                    mark["attrs"] is JsonObject attrs && (string?)attrs["kind"] == "internal" && attrs["ref"] is JsonObject reference)
                {
                    Links.Add((attrs, reference));
                }
            }
        }
        if (node["content"] is JsonArray content)
        {
            later.Push(content);
        }
    }
}

/// <summary>
/// Component keys: short random ids that stay the same for a component's whole life. A component saved without a key
/// gets one; keys are unique within a part, so paths like <c>sections[k:7Hq2]</c> are unambiguous.
/// </summary>
public static class ComponentKeys
{
    /// <summary>
    /// Visits every component or keyed list item in a part's values, outermost first, without building the walker's
    /// field sites or paths: the keys themselves are all most callers need, and a large list is walked on every patch.
    /// </summary>
    private static void Visit(ContentSchema schema, IFieldSet set, JsonObject values, string pointer, bool pointers, Action<JsonObject, string, bool> visit)
    {
        foreach (var field in set.Fields)
        {
            switch (field.Kind)
            {
                case FieldKind.Objects when values[field.Key] is JsonArray objects && field.Object is { } itemSchema:
                {
                    var fieldPointer = pointers ? pointer + "/" + field.Key : "";
                    for (var i = 0; i < objects.Count; i++)
                    {
                        if (objects[i] is JsonObject item)
                        {
                            visit(item, pointers ? fieldPointer + "/" + i : "", true);
                        }
                    }
                    for (var i = 0; i < objects.Count; i++)
                    {
                        if (objects[i] is JsonObject { } item && item["fields"] is JsonObject itemFields)
                        {
                            Visit(schema, itemSchema, itemFields, pointers ? fieldPointer + "/" + i + "/fields" : "", pointers, visit);
                        }
                    }
                    break;
                }
                case FieldKind.Object when values[field.Key] is JsonObject obj && field.Object is { } objectSchema:
                    Visit(schema, objectSchema, obj, pointers ? pointer + "/" + field.Key : "", pointers, visit);
                    break;
                case FieldKind.Component when values[field.Key] is JsonObject item:
                {
                    var itemPointer = pointers ? pointer + "/" + field.Key : "";
                    visit(item, itemPointer, false);
                    VisitComponent(schema, item, pointers ? itemPointer + "/fields" : "", pointers, visit);
                    break;
                }
                case FieldKind.Components when values[field.Key] is JsonArray items:
                {
                    var fieldPointer = pointers ? pointer + "/" + field.Key : "";
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (items[i] is JsonObject item)
                        {
                            visit(item, pointers ? fieldPointer + "/" + i : "", false);
                        }
                    }
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (items[i] is JsonObject item)
                        {
                            VisitComponent(schema, item, pointers ? fieldPointer + "/" + i + "/fields" : "", pointers, visit);
                        }
                    }
                    break;
                }
                case FieldKind.RichText when field.Components.Count > 0 && values[field.Key] is JsonObject doc && doc["content"] is JsonArray blocks:
                {
                    var fieldPointer = pointers ? pointer + "/" + field.Key : "";
                    for (var i = 0; i < blocks.Count; i++)
                    {
                        if (blocks[i] is JsonObject node && (string?)node["type"] == "component" && node["attrs"] is JsonObject attrs)
                        {
                            visit(attrs, pointers ? fieldPointer + "/content/" + i + "/attrs" : "", false);
                        }
                    }
                    for (var i = 0; i < blocks.Count; i++)
                    {
                        if (blocks[i] is JsonObject node && (string?)node["type"] == "component" && node["attrs"] is JsonObject attrs)
                        {
                            VisitComponent(schema, attrs, pointers ? fieldPointer + "/content/" + i + "/attrs/fields" : "", pointers, visit);
                        }
                    }
                    break;
                }
            }
        }
    }

    private static void VisitComponent(ContentSchema schema, JsonObject item, string fieldsPointer, bool pointers, Action<JsonObject, string, bool> visit)
    {
        if (item["fields"] is JsonObject fields && (string?)(item["componentType"] ?? item["type"]) is { } typeKey &&
            schema.FindType(typeKey) is { } type)
        {
            Visit(schema, type, fields, fieldsPointer, pointers, visit);
        }
    }

    /// <summary>
    /// Removes every component key, plain-object item key and rich-text component key from one field's value, in the
    /// input shape (components `{ type, fields }`, object items `{ fields }`, rich-text component nodes). Used for a
    /// type's starting content so each new entry gets fresh keys and none is shared.
    /// </summary>
    public static void Strip(ContentSchema schema, FieldSchema field, JsonNode? value)
    {
        if (value is null)
        {
            return;
        }
        switch (field.Kind)
        {
            case FieldKind.Component when value is JsonObject component:
                StripComponent(schema, component);
                break;
            case FieldKind.Components when value is JsonArray components:
                foreach (var item in components)
                {
                    if (item is JsonObject component)
                    {
                        StripComponent(schema, component);
                    }
                }
                break;
            case FieldKind.Object when value is JsonObject obj && field.Object is { } objectSchema:
                StripFields(schema, objectSchema, obj);
                break;
            case FieldKind.Objects when value is JsonArray objects && field.Object is { } itemSchema:
                foreach (var item in objects)
                {
                    if (item is JsonObject entry)
                    {
                        entry.Remove("key");
                        if (entry["fields"] is JsonObject itemFields)
                        {
                            StripFields(schema, itemSchema, itemFields);
                        }
                    }
                }
                break;
            case FieldKind.RichText when value is JsonObject doc:
                StripRichText(schema, doc);
                break;
        }
    }

    private static void StripComponent(ContentSchema schema, JsonObject component)
    {
        component.Remove("key");
        if ((string?)component["type"] is { } typeKey && component["fields"] is JsonObject fields
            && schema.FindTypeOrAlias(typeKey) is { IsComponent: true } componentType)
        {
            StripFields(schema, componentType, fields);
        }
    }

    private static void StripFields(ContentSchema schema, IFieldSet set, JsonObject fields)
    {
        foreach (var field in set.Fields)
        {
            if (fields.TryGetPropertyValue(field.Key, out var value))
            {
                Strip(schema, field, value);
            }
        }
    }

    private static void StripRichText(ContentSchema schema, JsonObject doc)
    {
        if (doc["content"] is not JsonArray blocks)
        {
            return;
        }
        foreach (var block in blocks)
        {
            if (block is not JsonObject node)
            {
                continue;
            }
            if ((string?)node["type"] == "component" && node["attrs"] is JsonObject attrs)
            {
                attrs.Remove("key");
                if ((string?)attrs["componentType"] is { } typeKey && attrs["fields"] is JsonObject fields
                    && schema.FindTypeOrAlias(typeKey) is { IsComponent: true } componentType)
                {
                    StripFields(schema, componentType, fields);
                }
            }
            if (node["content"] is JsonArray children)
            {
                StripRichTextContent(schema, children);
            }
        }
    }

    private static void StripRichTextContent(ContentSchema schema, JsonArray blocks)
    {
        foreach (var block in blocks)
        {
            if (block is not JsonObject node)
            {
                continue;
            }
            if ((string?)node["type"] == "component" && node["attrs"] is JsonObject attrs)
            {
                attrs.Remove("key");
                if ((string?)attrs["componentType"] is { } typeKey && attrs["fields"] is JsonObject fields
                    && schema.FindTypeOrAlias(typeKey) is { IsComponent: true } componentType)
                {
                    StripFields(schema, componentType, fields);
                }
            }
            if (node["content"] is JsonArray children)
            {
                StripRichTextContent(schema, children);
            }
        }
    }

    /// <summary>Whether a value of the field can hold a component or a keyed list item, at any depth.</summary>
    internal static bool CanHold(FieldSchema field) => field.HoldsAny(f =>
        f.Kind is FieldKind.Component or FieldKind.Components or FieldKind.Objects || (f.Kind == FieldKind.RichText && f.Components.Count > 0));

    /// <summary>The keys used anywhere in a part's values.</summary>
    public static HashSet<string> Collect(ContentSchema schema, IFieldSet set, JsonObject values)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        Visit(schema, set, values, "/fields", pointers: false, (item, _, _) =>
        {
            if (item["key"] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.TryGetValue<string>(out var key))
            {
                keys.Add(key);
            }
        });
        return keys;
    }

    /// <summary>Gives every component without a key a new one that isn't in <paramref name="taken"/> (which it extends).</summary>
    public static void Assign(ContentSchema schema, IFieldSet set, JsonObject values, HashSet<string> taken)
    {
        foreach (var component in ValueWalker.Components(schema, set, values))
        {
            if (component.Key is null)
            {
                component.Item["key"] = MatchedLists.NewKey(taken);
            }
        }
    }


    /// <summary>The key a part uses more than once, with its second holder's pointer and what the two holders are.</summary>
    internal sealed record DuplicateKey(string Key, string Pointer, bool Item, bool FirstItem)
    {
        public string Holder => (FirstItem, Item) switch
        {
            (false, false) => "component key",
            (true, true) => "item key",
            _ => "key",
        };

        public string Owner => (FirstItem, Item) switch
        {
            (false, false) => "component",
            (true, true) => "item",
            _ => "component and item",
        };
    }

    /// <summary>The first key used more than once in a part, with its second holder's pointer; null when every key is unique.</summary>
    internal static DuplicateKey? FindDuplicate(ContentSchema schema, IFieldSet set, JsonObject values)
    {
        // Each key's first holder: whether it is an item of a list of plain objects (else a component). The first pass
        // needs no pointers and allocates no paths; only a duplicate walks again to point at the second holder.
        var seen = new Dictionary<string, bool>(StringComparer.Ordinal);
        var duplicate = false;
        Visit(schema, set, values, "/fields", pointers: false, (item, _, isItem) =>
        {
            if (!duplicate && item["key"] is JsonValue value && value.GetValueKind() == JsonValueKind.String &&
                value.TryGetValue<string>(out var key) && !seen.TryAdd(key, isItem))
            {
                duplicate = true;
            }
        });
        if (!duplicate)
        {
            return null;
        }
        var pointed = new Dictionary<string, bool>(StringComparer.Ordinal);
        DuplicateKey? found = null;
        Visit(schema, set, values, "/fields", pointers: true, (item, pointer, isItem) =>
        {
            if (found is not null || item["key"] is not JsonValue value || value.GetValueKind() != JsonValueKind.String ||
                !value.TryGetValue<string>(out var key))
            {
                return;
            }
            if (!pointed.TryAdd(key, isItem))
            {
                found = new DuplicateKey(key, pointer + "/key", isItem, pointed[key]);
            }
        });
        return found;
    }

    /// <summary>Refuses a part whose components or list items share a key (keys are unique across every list and component in the part).</summary>
    /// <exception cref="ProblemException"><c>validation</c>/<c>fieldInvalid</c> pointing at the second holder of the key.</exception>
    public static void CheckUnique(ContentSchema schema, IFieldSet set, JsonObject values)
    {
        if (FindDuplicate(schema, set, values) is { } duplicate)
        {
            throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                $"The {duplicate.Holder} '{duplicate.Key}' is used more than once in this part of the entry: keys are unique across every list and component in the part, not only within one list.",
                $"Give each {duplicate.Owner} its own key, or leave out 'key' on new ones to have one generated; keys stay with what holds them.",
                [new ProblemError(duplicate.Pointer, "fieldInvalid", $"The key '{duplicate.Key}' is already used")]);
        }
    }
}
