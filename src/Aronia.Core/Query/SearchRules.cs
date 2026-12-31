using System.Runtime.CompilerServices;
using Aronia.Schema;

namespace Aronia.Query;

/// <summary>A searchable field's key, weight (<c>A</c>–<c>D</c>), whether it is rich text (its text blocks are indexed) and whether it is a reference (the target's title is indexed).</summary>
public sealed record SearchField(string Key, string Weight, bool RichText, bool Reference = false);

/// <summary>How a field that holds nested searchable fields is entered while a document is read.</summary>
public enum SearchChildKind
{
    /// <summary>A plain object value's fields (the value itself is the object).</summary>
    Object,

    /// <summary>A list of plain objects: each item's <c>fields</c> object.</summary>
    Objects,

    /// <summary>One embedded component (in <c>type</c>, with its <c>fields</c>).</summary>
    Component,

    /// <summary>A list of embedded components.</summary>
    Components,

    /// <summary>Components embedded in rich text's top-level content.</summary>
    RichText,
}

/// <summary>
/// A field that holds nested searchable fields: its kind and the component types or object type it leads to. The rules
/// are keyed by the holder type (or object) and its field, never by a full path, so a document is read once whatever the
/// combinations of components its type allows.
/// </summary>
public sealed class SearchChild
{
    public SearchChild(string Key, SearchChildKind Kind, IReadOnlyList<string>? Components = null, string? Object = null)
    {
        this.Key = Key;
        this.Kind = Kind;
        this.Components = Components;
        this.Object = Object;
        ComponentSet = Components is null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(Components, StringComparer.Ordinal);
    }

    public string Key { get; }

    public SearchChildKind Kind { get; }

    public IReadOnlyList<string>? Components { get; }

    public string? Object { get; }

    internal IReadOnlySet<string> ComponentSet { get; }
}

/// <summary>A field rule of a type, component type or plain object: its key, its own searchable field (when it is one), and the nested values it holds (when it holds any).</summary>
public sealed record SearchRule(string Key, SearchField? Field, SearchChild? Child);

/// <summary>The search rules of one entry type, component type or plain object type, in the type's field order.</summary>
public sealed class SearchRuleSet
{
    public SearchRuleSet(string key, IReadOnlyList<SearchRule> rules)
    {
        Key = key;
        Rules = rules;
        Fields = [.. rules.Where(r => r.Field is not null).Select(r => r.Field!)];
    }

    public string Key { get; }

    public IReadOnlyList<SearchRule> Rules { get; }

    /// <summary>The searchable fields declared directly on this set (not those of its components or objects).</summary>
    public IReadOnlyList<SearchField> Fields { get; }

    /// <summary>Whether this set, or a component/object it can hold, has a searchable field (text or a reference).</summary>
    public bool HasSearchable { get; internal set; }

    /// <summary>Whether this set, or a component/object it can hold, has a searchable text field.</summary>
    public bool HasText { get; internal set; }

    /// <summary>Whether this set, or a component/object it can hold, has a searchable reference field.</summary>
    public bool HasReferences { get; internal set; }

    /// <summary>Whether this set, or a component/object it can hold, has a searchable rich-text field.</summary>
    public bool HasRichText { get; internal set; }
}

/// <summary>
/// What a content schema searches: each entry type's rules and the component and plain-object rules they lead to. Rules
/// are keyed by type and field, so a document is read in one pass that follows its size, not the product of component
/// types over depth. Visibility, permission and withheld personal-data rules are applied when the rules are built, and
/// nested branches inherit them from every field above.
/// </summary>
public sealed class SearchRules
{
    private readonly IReadOnlyDictionary<string, SearchRuleSet> _components;
    private readonly IReadOnlyDictionary<string, SearchRuleSet> _objects;

    public SearchRules(IReadOnlyDictionary<string, SearchRuleSet> entryTypes, IReadOnlyDictionary<string, SearchRuleSet>? components = null,
        IReadOnlyDictionary<string, SearchRuleSet>? objects = null, ContentSchema? schema = null)
    {
        // Each set is copied: the flags below are worked out here, and a caller's set (or a cached one) must not change.
        EntryTypes = entryTypes.ToDictionary(p => p.Key, p => Copy(p.Value), StringComparer.Ordinal);
        _components = (components ?? new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal))
            .ToDictionary(p => p.Key, p => Copy(p.Value), StringComparer.Ordinal);
        _objects = (objects ?? new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal))
            .ToDictionary(p => p.Key, p => Copy(p.Value), StringComparer.Ordinal);
        Schema = schema;
        foreach (var set in AllSets())
        {
            set.HasText = Searches(set, new HashSet<SearchRuleSet>(), richText: false, references: false);
            set.HasReferences = Searches(set, new HashSet<SearchRuleSet>(), richText: false, references: true);
            set.HasSearchable = set.HasText || set.HasReferences;
            set.HasRichText = Searches(set, new HashSet<SearchRuleSet>(), richText: true, references: false);
        }
    }

    private static SearchRuleSet Copy(SearchRuleSet set) => new(set.Key, set.Rules);

    /// <summary>The content schema the rules were built from, when they were; null for rules made from fields alone.</summary>
    public ContentSchema? Schema { get; }

    /// <summary>Whether any entry type has a searchable reference field, at any depth.</summary>
    public bool HasAnyReferences => EntryTypes.Values.Any(t => t.HasReferences);

    public IReadOnlyDictionary<string, SearchRuleSet> EntryTypes { get; }

    public IReadOnlyDictionary<string, SearchRuleSet> Components => _components;

    public IReadOnlyDictionary<string, SearchRuleSet> Objects => _objects;

    public SearchRuleSet? EntryType(string type) => EntryTypes.GetValueOrDefault(type);

    /// <summary>The rules with one searchable field removed from a type's own fields (for a snippet test of another field set).</summary>
    public SearchRules WithoutField(string type, string key) => new(
        EntryTypes.ToDictionary(p => p.Key, p => p.Key == type ? new SearchRuleSet(p.Key, [.. p.Value.Rules.Where(r => r.Key != key)]) : p.Value, StringComparer.Ordinal),
        _components, _objects, Schema);

    /// <summary>The rules with every searchable reference field removed: what vector search embeds, since it never sends referenced titles to a provider.</summary>
    public SearchRules WithoutReferences => _withoutReferences ??= new SearchRules(
        EntryTypes.ToDictionary(p => p.Key, p => Without(p.Value), StringComparer.Ordinal),
        _components.ToDictionary(p => p.Key, p => Without(p.Value), StringComparer.Ordinal),
        _objects.ToDictionary(p => p.Key, p => Without(p.Value), StringComparer.Ordinal),
        Schema);

    private SearchRules? _withoutReferences;

    private static SearchRuleSet Without(SearchRuleSet set) =>
        new(set.Key, [.. set.Rules.Where(r => r.Field is not { Reference: true })]);

    /// <summary>Whether an entry type has a searchable reference field, its own or one inside its components or objects.</summary>
    public bool HasReferences(string type) => EntryType(type)?.HasReferences == true;

    /// <summary>Whether an entry type has a searchable rich-text field, its own or one inside its components or objects.</summary>
    public bool HasRichText(string type) => EntryType(type)?.HasRichText == true;

    /// <summary>The entry type's top-level field keys that hold searchable text (its own or nested): what a document cut for snippets keeps.</summary>
    public IReadOnlyList<string> RootKeys(string type) =>
        EntryType(type) is { } root
            ? [.. root.Rules.Where(r => r.Field is { Reference: false } || (r.Child is { } child && Targets(child).Any(t => t.HasText))).Select(r => r.Key)]
            : [];

    /// <summary>The entry type's top-level field keys that hold searchable references (its own or nested): what a document cut for indexing keeps.</summary>
    public IReadOnlyList<string> ReferenceRootKeys(string type) =>
        EntryType(type) is { } root
            ? [.. root.Rules.Where(r => r.Field is { Reference: true } || (r.Child is { } child && Targets(child).Any(t => t.HasReferences))).Select(r => r.Key)]
            : [];

    /// <summary>The entry type's top-level field keys a search index read keeps: text and references.</summary>
    public IReadOnlyList<string> IndexRootKeys(string type) =>
        [.. RootKeys(type).Concat(ReferenceRootKeys(type)).Distinct(StringComparer.Ordinal)];

    /// <summary>The locales a reference is resolved in when reading <paramref name="locale"/>, from the model's schema when there is one.</summary>
    public IReadOnlyList<string> ReadingChain(string? siteId, string locale) => Schema?.ReadingChain(siteId, locale) ?? [locale];

    /// <summary>Whether a type key is an asset type (whose title is never indexed as a reference).</summary>
    public bool IsAsset(string type) => Schema?.FindTypeOrAlias(type)?.Kind == ContentTypeKind.Asset;

    /// <summary>The rule sets a child field leads to.</summary>
    public IEnumerable<SearchRuleSet> Targets(SearchChild child) => child.Kind switch
    {
        SearchChildKind.Object or SearchChildKind.Objects => _objects.TryGetValue(child.Object ?? "", out var obj) ? [obj] : [],
        _ => child.Components is { } keys ? keys.Select(k => _components.GetValueOrDefault(k)).OfType<SearchRuleSet>() : [],
    };

    private IEnumerable<SearchRuleSet> AllSets()
    {
        var seen = new HashSet<SearchRuleSet>();
        foreach (var set in EntryTypes.Values.Concat(_components.Values).Concat(_objects.Values))
        {
            if (seen.Add(set))
            {
                yield return set;
            }
        }
    }

    private bool Searches(SearchRuleSet set, HashSet<SearchRuleSet> seen, bool richText, bool references)
    {
        if (!seen.Add(set))
        {
            return false;
        }
        foreach (var rule in set.Rules)
        {
            if (rule.Field is { } field && field.Reference == references && (!richText || field.RichText))
            {
                return true;
            }
            if (rule.Child is { } child && Targets(child).Any(t => Searches(t, seen, richText, references)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Rules for a single entry type with top-level searchable fields only (tests and simple callers).</summary>
    public static SearchRules Of(string type, params SearchField[] fields) => new(new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal)
    {
        [type] = new(type, [.. fields.Select(f => new SearchRule(f.Key, f, null))]),
    });

    /// <summary>Rules with only top-level searchable fields, per entry type.</summary>
    public static SearchRules FromFields(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields) => new(fields.ToDictionary(
        p => p.Key, p => new SearchRuleSet(p.Key, [.. p.Value.Select(f => new SearchRule(f.Key, f, null))]), StringComparer.Ordinal));

    // Registered ContentSchema instances never change once published; schema follow builds on a copy before swapping.
    private static readonly ConditionalWeakTable<ContentSchema, RuleCache> Cached = new();

    private sealed class RuleCache
    {
        private readonly SearchRules?[] _rules = new SearchRules?[2];
        private readonly object _gate = new();

        public SearchRules Get(ContentSchema schema, bool personal)
        {
            var index = personal ? 1 : 0;
            var existing = Volatile.Read(ref _rules[index]);
            if (existing is not null)
            {
                return existing;
            }
            lock (_gate)
            {
                existing = _rules[index];
                if (existing is not null)
                {
                    return existing;
                }
                var built = BuildCore(schema, personal);
                Volatile.Write(ref _rules[index], built);
                return built;
            }
        }
    }

    /// <summary>Builds the rules of a schema, with the model's own and followed rules and <paramref name="personal"/> applied.</summary>
    public static SearchRules Build(ContentSchema schema, bool personal = true)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return Cached.GetValue(schema, static _ => new RuleCache()).Get(schema, personal);
    }

    private static SearchRules BuildCore(ContentSchema schema, bool personal)
    {
        var components = new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal);
        foreach (var type in schema.Types.Where(t => t.IsComponent))
        {
            components[type.Key] = BuildSet(type, nested: true, personal);
        }
        var objects = new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal);
        foreach (var obj in schema.Objects)
        {
            objects[obj.Name] = BuildSet(obj, nested: true, personal);
        }
        var entries = new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal);
        foreach (var type in schema.Types.Where(t => t.CanBeEntry))
        {
            entries[type.Key] = BuildSet(type, nested: false, personal);
        }
        return new SearchRules(entries, components, objects, schema);

        static SearchRuleSet BuildSet(IFieldSet set, bool nested, bool personal)
        {
            var rules = new List<SearchRule>();
            foreach (var field in set.Fields)
            {
                var ownLevel = !nested;
                var hidden = field.Visibility is not null
                    || (!ownLevel && field.RequiredPermissions.Count > 0)
                    || (!personal && (field.PersonalData || (ownLevel && set is ContentTypeSchema owner && owner.IsPersonal(field.Key))));
                var branchHidden = field.Visibility is not null
                    || field.RequiredPermissions.Count > 0
                    || (!personal && (field.PersonalData || (ownLevel && set is ContentTypeSchema owner2 && owner2.IsPersonal(field.Key))));
                SearchField? searchable = null;
                if (field.Manifest.Searchable is { } weight && !hidden
                    && (ownLevel || field.Kind is FieldKind.Text or FieldKind.Slug or FieldKind.RichText or FieldKind.Ref or FieldKind.Refs))
                {
                    var reference = field.Kind is FieldKind.Ref or FieldKind.Refs;
                    searchable = new SearchField(field.Key, weight, !reference && field.Kind == FieldKind.RichText, reference);
                }
                SearchChild? child = null;
                if (!branchHidden)
                {
                    child = field.Kind switch
                    {
                        FieldKind.Object when field.Object is { } obj => new SearchChild(field.Key, SearchChildKind.Object, Object: obj.Name),
                        FieldKind.Objects when field.Object is { } obj => new SearchChild(field.Key, SearchChildKind.Objects, Object: obj.Name),
                        FieldKind.Component => new SearchChild(field.Key, SearchChildKind.Component, Components: Distinct(field.Components)),
                        FieldKind.Components => new SearchChild(field.Key, SearchChildKind.Components, Components: Distinct(field.Components)),
                        FieldKind.RichText when field.Components.Count > 0 => new SearchChild(field.Key, SearchChildKind.RichText, Components: Distinct(field.Components)),
                        _ => null,
                    };
                }
                if (searchable is not null || child is not null)
                {
                    rules.Add(new SearchRule(field.Key, searchable, child));
                }
            }
            return new SearchRuleSet(set is ContentTypeSchema type ? type.Key : ((ObjectSchema)set).Name, rules);
        }

        static IReadOnlyList<string> Distinct(IReadOnlyList<string> keys) => [.. keys.Distinct(StringComparer.Ordinal)];
    }
}
