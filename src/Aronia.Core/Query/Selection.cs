using System.Collections.Concurrent;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Query;

/// <summary>
/// A parsed <c>select</c> (docs/spec/06-api.md#paging-selection-filtering): which fields of an entry, plain object or
/// component are returned, and which references are expanded into full entries. The same tree serves the REST syntax
/// (<c>heading,author{name},sections{...hero{headline}}</c>), batch sub-queries and, from v1, GraphQL selection sets.
/// </summary>
public sealed class Selection
{
    /// <summary>Everything: all own fields, references as stubs. What a missing <c>select</c> means.</summary>
    public static Selection All { get; } = new(true, false, new Dictionary<string, FieldSelection>(StringComparer.Ordinal), new Dictionary<string, Selection>(StringComparer.Ordinal));

    public Selection(bool all, bool sys, IReadOnlyDictionary<string, FieldSelection> fields, IReadOnlyDictionary<string, Selection> fragments)
    {
        IncludesAll = all;
        Sys = sys;
        Fields = fields;
        Fragments = fragments;
    }

    /// <summary><c>*</c>: every own field (the default when nothing else is named).</summary>
    public bool IncludesAll { get; }

    /// <summary><c>sys</c> was named. Entries always carry <c>sys</c>; naming only <c>sys</c> returns no fields.</summary>
    public bool Sys { get; }

    /// <summary>Fields named explicitly, with what is selected inside them.</summary>
    public IReadOnlyDictionary<string, FieldSelection> Fields { get; }

    /// <summary>Per component type (<c>...hero{headline}</c>): the selection for components of that type.</summary>
    public IReadOnlyDictionary<string, Selection> Fragments { get; }

    /// <summary>Whether a field is returned.</summary>
    public bool Includes(string field) => IncludesAll || Fields.ContainsKey(field);

    /// <summary>The selection for a component of <paramref name="type"/>: its fragment, or this selection's own fields.</summary>
    public Selection ForComponent(string type) =>
        Fragments.TryGetValue(type, out var fragment) ? fragment
        : Fragments.Count > 0 && Fields.Count == 0 && !IncludesAll ? Empty
        : this;

    private static readonly Selection Empty = new(false, false, new Dictionary<string, FieldSelection>(StringComparer.Ordinal), new Dictionary<string, Selection>(StringComparer.Ordinal));

    /// <summary>
    /// The selection for an entry of <paramref name="type"/> where the selection is per entry type (M9-A, the GraphQL
    /// spike: <c>... on Article { heading }</c>, in REST <c>...article{heading}</c> at an entry's level): the fields
    /// selected for every type, with those of the type's fragment. Without fragments, the selection itself.
    /// </summary>
    public Selection ForEntryType(string type)
    {
        if (Fragments.Count == 0)
        {
            return this;
        }
        var cache = LazyInitializer.EnsureInitialized(ref _byEntryType, static () => new(StringComparer.Ordinal));
        return cache.GetOrAdd(type, static (key, self) => self.EntryTypeSelection(key), this);
    }

    private ConcurrentDictionary<string, Selection>? _byEntryType;

    private static readonly IReadOnlyDictionary<string, Selection> NoFragments =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, Selection>(new Dictionary<string, Selection>(StringComparer.Ordinal));

    private Selection EntryTypeSelection(string type)
    {
        var shared = new Selection(IncludesAll, Sys, Fields, NoFragments);
        return Fragments.TryGetValue(type, out var fragment) ? Merge(shared, fragment) : shared;
    }

    /// <summary>Two selections as one: every field either names (sub-selections merged), every fragment, <c>*</c> and <c>sys</c> if either has them.</summary>
    public static Selection Merge(Selection a, Selection b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        var fields = new Dictionary<string, FieldSelection>(a.Fields, StringComparer.Ordinal);
        foreach (var (key, field) in b.Fields)
        {
            fields[key] = fields.TryGetValue(key, out var other) ? FieldSelection.Merge(other, field) : field;
        }
        var fragments = new Dictionary<string, Selection>(a.Fragments, StringComparer.Ordinal);
        foreach (var (key, fragment) in b.Fragments)
        {
            fragments[key] = fragments.TryGetValue(key, out var other) ? Merge(other, fragment) : fragment;
        }
        return new Selection(a.IncludesAll || b.IncludesAll, a.Sys || b.Sys, fields, fragments);
    }

    /// <summary>How deep references are expanded below this selection (0 when every reference stays a stub).</summary>
    public int Depth => _depth ??= Math.Max(Fields.Values.Select(f => f.Expand is { } e ? 1 + e.Depth : f.Nested?.Depth ?? 0).DefaultIfEmpty(0).Max(),
        Fragments.Values.Select(f => f.Depth).DefaultIfEmpty(0).Max());

    private int? _depth;

    /// <summary>
    /// The keys of every reference field this selection expands, inside plain objects and components too, but not inside what
    /// they expand to: a field's <see cref="FieldSelection.Expand"/> isn't followed. GraphQL's selections put a field's
    /// sub-selection in its <see cref="FieldSelection.Nested"/> too, so for them the keys selected inside what a field expands
    /// to are here as well; that loads more entries whole than needed, never fewer. Walks a part the selection repeats once
    /// (forty component types in each other are millions of places).
    /// </summary>
    internal IReadOnlySet<string> Expanded => _expanded ??= CollectExpanded();

    private IReadOnlySet<string>? _expanded;

    private HashSet<string> CollectExpanded()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<Selection>(ReferenceEqualityComparer.Instance);
        var waiting = new Stack<Selection>([this]);
        while (waiting.TryPop(out var selection))
        {
            if (selection.Depth == 0 || !seen.Add(selection))
            {
                continue;
            }
            foreach (var (key, field) in selection.Fields)
            {
                if (field.Expand is not null)
                {
                    keys.Add(key);
                }
                if (field.Nested is { } nested)
                {
                    waiting.Push(nested);
                }
            }
            foreach (var fragment in selection.Fragments.Values)
            {
                waiting.Push(fragment);
            }
        }
        return keys;
    }

    /// <summary>
    /// What checking this selection came to, for one that is read with again and again (the includes a front end's
    /// templates declare); null for a request's own, which is checked once.
    /// </summary>
    internal ConcurrentDictionary<(ContentSchema Schema, string Types), Selection>? Checked { get; private init; }

    /// <summary>This selection, remembering what checking it came to.</summary>
    internal Selection Reusable() => Checked is not null ? this : new(IncludesAll, Sys, Fields, Fragments) { Checked = new() };

    private sealed record KeptFieldKeys(IReadOnlySet<string> Keys);

    /// <summary>Most entries each field-key cache keeps before it is cleared and the entry just made is kept.</summary>
    private const int MaxFieldCache = 64;

    private ConcurrentDictionary<(ContentSchema Schema, string Type, string Reader), KeptFieldKeys>? _keptKeys;

    private ConcurrentDictionary<(ContentSchema Schema, string Types, string Reader), DocumentFieldCut>? _fieldCuts;

    /// <summary>
    /// A bounded cache: the entry just made is kept when the cache grows past <see cref="MaxFieldCache"/>, clearing the
    /// rest. Ordinary request selections keep a handful of entries (one per type and reader); reusable selections read
    /// by many visitor groups cannot grow without bound.
    /// </summary>
    private static TValue Cached<TKey, TValue>(ref ConcurrentDictionary<TKey, TValue>? cache, TKey key, Func<TKey, TValue> make) where TKey : notnull
    {
        var map = LazyInitializer.EnsureInitialized(ref cache, static () => new());
        var value = map.GetOrAdd(key, make);
        if (map.Count > MaxFieldCache)
        {
            map.Clear();
            map.TryAdd(key, value);
        }
        return value;
    }

    /// <summary>
    /// The stored field keys a document of <paramref name="type"/> keeps whole for this selection (matched to the
    /// shaper's <see cref="DocumentShaper.KeptKeys"/>): each selected field's <see cref="FieldSchema.ReadKeys"/> whose
    /// visibility admits <paramref name="reader"/>, and the type's computed values; null when every field is kept
    /// (<c>*</c>). A type this schema doesn't know keeps none. Cached per schema, type and reader.
    /// </summary>
    internal IReadOnlySet<string>? KeptKeys(ContentSchema schema, ContentTypeSchema? type, Reader reader)
    {
        var own = type is null ? this : ForEntryType(type.Key);
        if (own.IncludesAll)
        {
            return null;
        }
        return Cached(ref _keptKeys, (schema, type?.Key ?? "", reader.Key), _ => ComputeKept(own, type, reader)).Keys;
    }

    /// <summary>How to cut documents of <paramref name="types"/> for this selection: per type, its kept field keys (null for every field of a type that includes all). Cached per schema, types and reader.</summary>
    internal DocumentFieldCut CutFields(ContentSchema schema, IReadOnlyList<ContentTypeSchema> types, Reader reader)
    {
        var ordered = types.OrderBy(t => t.Key, StringComparer.Ordinal).ToList();
        var typesKey = string.Join("\u001f", ordered.Select(t => t.Key));
        return Cached(ref _fieldCuts, (schema, typesKey, reader.Key), _ =>
        {
            var map = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
            foreach (var type in ordered)
            {
                var keys = KeptKeys(schema, type, reader);
                map[type.Key] = keys is null ? null : [.. keys.Order(StringComparer.Ordinal)];
            }
            return new DocumentFieldCut(map);
        });
    }

    private static KeptFieldKeys ComputeKept(Selection own, ContentTypeSchema? type, Reader reader)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (type is null)
        {
            // A type only the applied model has: shaping leaves out every field, so none is read.
            return new KeptFieldKeys(keys);
        }
        foreach (var computed in type.Computed.Where(c => c.Admits(reader)))
        {
            keys.Add(computed.Key);
        }
        foreach (var name in own.Fields.Keys)
        {
            var field = type.FindField(name) ?? type.Fields.FirstOrDefault(f => f.GoesBy(name));
            if (field is not null && (field.Visibility is null || field.Admits(reader)))
            {
                // A hidden field is never read, even as a pending computed property's fallback input.
                keys.UnionWith(field.ReadKeys);
            }
        }
        return new KeptFieldKeys(keys);
    }

    /// <summary>The canonical text of the selection: equal selections print equally (sorted), for cache keys and cursors.</summary>
    public override string ToString()
    {
        var parts = new List<string>();
        if (IncludesAll)
        {
            parts.Add("*");
        }
        if (Sys)
        {
            parts.Add("sys");
        }
        parts.AddRange(Fields.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + f.Value));
        parts.AddRange(Fragments.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => "..." + f.Key + "{" + f.Value + "}"));
        return string.Join(",", parts);
    }
}

/// <summary>What is selected inside one field.</summary>
/// <param name="Expand">For a reference, link or asset field: the selection of the referenced entry, which is then returned whole instead of as a stub.</param>
/// <param name="Nested">For a plain object, a list of them, or components: the selection inside.</param>
/// <param name="Presets">For an asset field: the image presets requested (<c>hero:card:wide</c>).</param>
public sealed record FieldSelection(Selection? Expand, Selection? Nested, IReadOnlyList<string> Presets)
{
    /// <summary>A field read only as a computed value's input for a typed read's model, not part of its returned document.</summary>
    internal bool ComputedInput { get; init; }

    /// <summary>Both selections of one field as one.</summary>
    public static FieldSelection Merge(FieldSelection a, FieldSelection b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        static Selection? Both(Selection? x, Selection? y) => x is null ? y : y is null ? x : Selection.Merge(x, y);
        return new FieldSelection(Both(a.Expand, b.Expand), Both(a.Nested, b.Nested), [.. a.Presets.Union(b.Presets, StringComparer.Ordinal)])
        {
            ComputedInput = a.ComputedInput && b.ComputedInput,
        };
    }

    public override string ToString() =>
        string.Concat(Presets.Order(StringComparer.Ordinal).Select(p => ":" + p)) + ((Expand ?? Nested) is { } inner ? "{" + inner + "}" : "");
}

/// <summary>Parses and checks <c>select</c> against the manifest, with typed errors (<c>usage</c>/<c>badSelect</c>).</summary>
public static class SelectParser
{
    /// <summary>The deepest reference expansion a selection may ask for (06: the default maximum depth is 3).</summary>
    public const int MaxDepth = 3;

    /// <summary>Parses the compact syntax. Null or empty is <see cref="Selection.All"/>.</summary>
    public static Selection Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Selection.All;
        }
        var position = 0;
        var selection = ParseList(text, ref position, 0);
        if (position < text.Length)
        {
            throw Bad(text, position, $"unexpected '{text[position]}'");
        }
        return selection;
    }

    private static Selection ParseList(string text, ref int position, int nesting)
    {
        if (nesting > 12)
        {
            throw Bad(text, position, "it nests too deeply");
        }
        var all = false;
        var sys = false;
        var fields = new Dictionary<string, FieldSelection>(StringComparer.Ordinal);
        var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
        while (true)
        {
            SkipSpace(text, ref position);
            if (position >= text.Length || text[position] is '}' or ',')
            {
                throw Bad(text, position, "a field name is missing");
            }
            if (text[position] == '*')
            {
                position++;
                all = true;
            }
            else if (text.AsSpan(position).StartsWith("..."))
            {
                position += 3;
                var type = Name(text, ref position);
                SkipSpace(text, ref position);
                if (position >= text.Length || text[position] != '{')
                {
                    throw Bad(text, position, $"'...{type}' needs a selection in braces");
                }
                position++;
                var inner = ParseList(text, ref position, nesting + 1);
                Expect(text, ref position, '}');
                if (!fragments.TryAdd(type, inner))
                {
                    throw Bad(text, position, $"'...{type}' is selected twice");
                }
            }
            else
            {
                var name = Name(text, ref position);
                var presets = new List<string>();
                while (position < text.Length && text[position] == ':')
                {
                    position++;
                    presets.Add(Name(text, ref position));
                }
                SkipSpace(text, ref position);
                Selection? inner = null;
                if (position < text.Length && text[position] == '{')
                {
                    position++;
                    inner = ParseList(text, ref position, nesting + 1);
                    Expect(text, ref position, '}');
                }
                if (name == "sys" && presets.Count == 0 && inner is null)
                {
                    sys = true;
                }
                else if (!fields.TryAdd(name, new FieldSelection(inner, inner, presets)))
                {
                    throw Bad(text, position, $"'{name}' is selected twice");
                }
            }
            SkipSpace(text, ref position);
            if (position < text.Length && text[position] == ',')
            {
                position++;
                continue;
            }
            return new Selection(all || (fields.Count == 0 && fragments.Count == 0 && !sys), sys, fields, fragments);
        }
    }

    private static string Name(string text, ref int position)
    {
        SkipSpace(text, ref position);
        var start = position;
        while (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) || text[position] == '_'))
        {
            position++;
        }
        if (position == start)
        {
            throw Bad(text, position, position < text.Length ? $"unexpected '{text[position]}'" : "it ends early");
        }
        return text[start..position];
    }

    private static void Expect(string text, ref int position, char c)
    {
        SkipSpace(text, ref position);
        if (position >= text.Length || text[position] != c)
        {
            throw Bad(text, position, $"'{c}' is missing");
        }
        position++;
    }

    private static void SkipSpace(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position]))
        {
            position++;
        }
    }

    private static ProblemException Bad(string text, int position, string message) =>
        Fail.Usage(UsageReason.BadSelect, $"The select doesn't parse at position {position}: {message}.",
            "Write select like heading,author{name},sections{...hero{headline}}.", [new ProblemError("/select", "badSelect", message)]);

    /// <summary>
    /// Checks a selection against a content type: every field exists, sub-selections go only into fields that have
    /// something inside (references, objects, components), fragments name allowed component types, presets exist, and
    /// reference expansion stays within <see cref="MaxDepth"/>. Resolves each field's sub-selection into the right slot.
    /// </summary>
    public static Selection Check(Selection selection, ContentSchema schema, IFieldSet set, IReadOnlyCollection<string> presets, string path = "")
    {
        var resolved = CheckSet(selection, new Context(schema, presets, []), set, path, 0);
        if (resolved.Depth > MaxDepth)
        {
            throw Fail.Usage(UsageReason.BadSelect, $"The select expands references {resolved.Depth} levels deep; at most {MaxDepth} are allowed.",
                "Select fewer nested references; deeper ones come back as stubs with a title and URL.", [new ProblemError("/select", "badSelect", "too deep")]);
        }
        return resolved;
    }

    /// <summary>
    /// One check. A component type's fragment is checked once per type and depth however often the selection repeats it: a
    /// template's includes name the same one wherever the type can nest (which is exponential in the model otherwise).
    /// </summary>
    private sealed record Context(ContentSchema Schema, IReadOnlyCollection<string> Presets, Dictionary<(Selection Fragment, IFieldSet Type, int Depth), Selection> Fragments);

    private static Selection CheckFragment(Selection fragment, Context context, IFieldSet type, string path, int depth)
    {
        if (!context.Fragments.TryGetValue((fragment, type, depth), out var resolved))
        {
            context.Fragments[(fragment, type, depth)] = resolved = CheckSet(fragment, context, type, path, depth);
        }
        return resolved;
    }

    private static Selection CheckSet(Selection selection, Context context, IFieldSet set, string path, int depth)
    {
        if (selection.Fragments.Count > 0)
        {
            throw Error(path, $"'...{selection.Fragments.Keys.First()}' selects a component type, but {Describe(path)} isn't a component field");
        }
        var fields = new Dictionary<string, FieldSelection>(StringComparer.Ordinal);
        foreach (var (name, field) in selection.Fields)
        {
            var schemaField = set.FindField(name)
                ?? (set as ContentTypeSchema)?.FindByAlias(name)
                ?? (set as ContentTypeSchema)?.Computed.FirstOrDefault(c => c.Key == name)
                ?? throw Error(path, $"{Describe(path)} has no field '{name}'",
                    set.Fields.Select(f => f.Key).Concat((set as ContentTypeSchema)?.Computed.Select(c => c.Key) ?? []).Distinct());
            fields[name] = CheckField(field, context, schemaField, Join(path, name), depth);
        }
        return new Selection(selection.IncludesAll, selection.Sys, fields, new Dictionary<string, Selection>(StringComparer.Ordinal));
    }

    private static FieldSelection CheckField(FieldSelection field, Context context, FieldSchema schemaField, string path, int depth)
    {
        var (schema, presets, _) = context;
        if (field.Presets.Count > 0)
        {
            if (schemaField.Kind != FieldKind.Asset)
            {
                throw Error(path, $"'{path}' isn't an asset field, so it takes no image presets");
            }
            if (field.Presets.FirstOrDefault(p => !presets.Contains(p)) is { } unknown)
            {
                throw Error(path, $"there is no image preset '{unknown}'", presets);
            }
        }
        var inner = field.Expand;
        if (inner is null)
        {
            return field with { Expand = null, Nested = null };
        }
        switch (schemaField.Kind)
        {
            case FieldKind.Ref or FieldKind.Refs or FieldKind.Asset or FieldKind.Link:
            {
                // A link may point to any entry type; a reference may point only to its targets, and none when it has none.
                var targets = schemaField.Kind == FieldKind.Link
                    ? schema.Types.Where(t => t.CanBeEntry).ToList()
                    : schemaField.Targets.Select(schema.FindType).OfType<ContentTypeSchema>().ToList();
                var expanded = CheckTargets(inner, context, targets, path, depth + 1);
                return field with { Expand = expanded, Nested = null };
            }
            case FieldKind.Object or FieldKind.Objects when schemaField.Object is { } objectType:
                return field with { Expand = null, Nested = CheckSet(inner, context, objectType, path, depth) };
            case FieldKind.Component or FieldKind.Components:
            case FieldKind.RichText when schemaField.Components.Count > 0:
            {
                var allowed = schemaField.Components.Select(schema.FindType).OfType<ContentTypeSchema>().ToList();
                var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
                foreach (var (type, fragment) in inner.Fragments)
                {
                    var componentType = allowed.FirstOrDefault(t => t.Key == type)
                        ?? throw Error(path, $"'{path}' doesn't allow components of type '{type}'", allowed.Select(t => t.Key));
                    fragments[type] = CheckFragment(fragment, context, componentType, path + "{..." + type + "}", depth);
                }
                var common = new Dictionary<string, FieldSelection>(StringComparer.Ordinal);
                foreach (var (name, sub) in inner.Fields)
                {
                    var owners = allowed.Where(t => t.FindField(name) is not null).ToList();
                    if (owners.Count == 0)
                    {
                        throw Error(path, $"no component type '{path}' allows has a field '{name}'", allowed.SelectMany(t => t.Fields.Select(f => f.Key)).Distinct());
                    }
                    common[name] = CheckField(sub, context, owners[0].FindField(name)!, Join(path, name), depth);
                }
                return field with { Expand = null, Nested = new Selection(inner.IncludesAll, inner.Sys, common, fragments) };
            }
            default:
                throw Error(path, $"'{path}' is a {schemaField.Kind.ToString().ToLowerInvariant()} field, which has nothing to select inside");
        }
    }

    /// <summary>A referenced entry's selection: checked against every type the field may point to (a field another target lacks is allowed if one has it).</summary>
    private static Selection CheckTargets(Selection selection, Context context, IReadOnlyList<ContentTypeSchema> targets, string path, int depth)
    {
        var schema = context.Schema;
        if (depth > MaxDepth + 1)
        {
            return selection;
        }
        if (targets.Count == 0)
        {
            if (selection.IncludesAll || selection.Fields.Count > 0 || selection.Fragments.Count > 0)
            {
                throw Error(path, $"'{path}' has no target types, so nothing in it can be selected");
            }
            return selection;
        }
        // Per entry type (M9-A): each fragment must name a type the field may point to, and is checked against it with
        // the shared fields merged in (the shaper picks a referenced entry's by its type, ForEntryType).
        var checkedFragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
        foreach (var (type, fragment) in selection.Fragments)
        {
            var target = targets.FirstOrDefault(t => t.Key == type)
                ?? throw Error(path, $"'{path}' can't point to an entry of type '{type}'", targets.Select(t => t.Key));
            var shared = new Selection(selection.IncludesAll, selection.Sys, selection.Fields, new Dictionary<string, Selection>(StringComparer.Ordinal));
            checkedFragments[type] = CheckTargets(Selection.Merge(shared, fragment), context, [target], path, depth);
        }
        var fields = new Dictionary<string, FieldSelection>(StringComparer.Ordinal);
        foreach (var (name, field) in selection.Fields)
        {
            var owner = targets.FirstOrDefault(t => Selectable(t, name) is not null)
                ?? throw Error(path, $"{(targets.Count == 1 ? $"'{targets[0].Key}'" : "none of " + string.Join(", ", targets.Select(t => $"'{t.Key}'")))} has a field '{name}'",
                    targets.SelectMany(t => t.Fields.Select(f => f.Key).Concat(t.Computed.Select(c => c.Key))).Distinct());
            fields[name] = CheckField(field, context, Selectable(owner, name)!, Join(path, name), depth);
        }
        return new Selection(selection.IncludesAll, selection.Sys, fields, checkedFragments);
    }

    private static FieldSchema? Selectable(ContentTypeSchema type, string name) =>
        type.FindByAlias(name) ?? type.Computed.FirstOrDefault(c => c.Key == name);

    private static string Join(string path, string name) => path.Length == 0 ? name : path + "." + name;

    private static string Describe(string path) => path.Length == 0 ? "the type" : $"'{path}'";

    private static ProblemException Error(string path, string message, IEnumerable<string>? allowed = null)
    {
        var list = allowed?.Order(StringComparer.Ordinal).ToList();
        return Fail.Usage(UsageReason.BadSelect, $"The select can't be applied: {message}.",
            list is { Count: > 0 } ? $"Allowed here: {string.Join(", ", list)}." : "Check the field keys in the schema (GET /schema).",
            [new ProblemError("/select", "badSelect", message)]);
    }
}
