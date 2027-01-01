using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;

namespace Aronia.Schema;

public enum FieldKind
{
    Text,
    Number,
    Boolean,
    Date,
    Time,
    Instant,
    RichText,
    Slug,
    Link,
    Ref,
    Refs,
    Asset,
    Component,
    Components,
    Object,
    Decimal,
    Enum,

    /// <summary>A list of plain objects, each with a key: <c>[{ "key", "fields" }]</c>.</summary>
    Objects,
    List,
    Geo,
    Json,

    /// <summary>An asset's blob: <c>{ "sha256", "name", "focalPoint", "mediaType", "size", "width", "height", "duration", "createdAt" }</c>.</summary>
    Blob,
}

public enum NumberFormat
{
    None,
    Int32,
    Int64,
    Float64,
}

public enum ContentTypeKind
{
    Page,
    Entry,
    Component,
    Asset,
}

/// <summary>Where a field's values sit on the walk through an entry, for matched lists and invariant item fields.</summary>
public enum MatchedContext
{
    /// <summary>The entry's own fields: a <c>[Matched]</c> components list here is a matched list of its own.</summary>
    Entry,

    /// <summary>Embedded in an ordinary list, a single component or rich text: <c>[Matched]</c> does not count, and item fields are per language.</summary>
    Embedded,

    /// <summary>Inside a matched item: nested component lists and plain-object lists are matched too, and an item field's <c>[Invariant]</c> is the same in every language.</summary>
    MatchedItem,

    /// <summary>Inside an invariant value: everything in it is the same in every language, and <c>[Matched]</c> or <c>[Invariant]</c> further in adds nothing.</summary>
    Invariant,
}

/// <summary>A field as the domain core uses it, parsed from the manifest.</summary>
public sealed class FieldSchema
{
    /// <summary>The name a field's visibility gives for no reader on the Query API (<c>Visibility.Nobody</c>).</summary>
    public const string NobodyName = "nobody";

    /// <summary>
    /// Who reads the field on the Query API (M20-B, docs/spec/09-security.md#visibility-m20), or null for every reader. A
    /// reader it doesn't admit gets the entry without the field (<see cref="Admits"/>). On a host running an older model
    /// than the applied one, a reader must be admitted by both models (<see cref="ContentSchema.Follow"/>).
    /// </summary>
    public Content.VisibilityRule? Visibility { get; private set; }

    /// <summary>The visibility this manifest declares, whatever model the database has applied: what a schema plan compares.</summary>
    internal Content.VisibilityRule? DeclaredVisibility { get; }

    /// <summary>
    /// The permissions changing the field needs, all of them (<c>[RequiresPermission]</c>): the one the manifest declares, and
    /// on a host running an older model than the applied one, also the one the applied model asks for.
    /// </summary>
    public IReadOnlyList<string> RequiredPermissions { get; private set; }

    /// <summary>The first of the <see cref="RequiredPermissions"/> an actor doesn't have; null when they may change the field.</summary>
    public string? MissingPermission(Operations.Actor actor) => RequiredPermissions.FirstOrDefault(p => !actor.HasPermission(p));

    /// <summary>
    /// Whether the field holds personal data (<c>[PersonalData]</c>): by this manifest, or, on a host running an older model
    /// than the applied one, by either.
    /// </summary>
    public bool PersonalData { get; private set; }

    /// <summary>
    /// Whether the field is marked <c>[RequiresTargetLanguage]</c>: publishing requires each target to have a variant in
    /// every language the entry is live in, or follows the applied model when a host runs an older one.
    /// </summary>
    public bool RequiresTargetLanguage { get; private set; }

    /// <summary>
    /// Whether a value index holds the field's text, so that it can be no longer than <see cref="Content.FieldValues.MaxIndexedBytes"/>: a
    /// text or slug that is <c>[Filterable]</c>, a slug that is <c>[Sortable]</c> (a sortable text field is sorted by its bounded key, not
    /// its value), or the key of a keyed singleton; on a host running an older model than the applied one, in either model. (A list's index
    /// holds its items' hashes, which no length matters to.)
    /// </summary>
    public bool IndexesText { get; private set; }

    /// <summary>The attributes to leave off for the field to have no value index, as an advice names them.</summary>
    internal string ValueIndexAttributes => Kind == FieldKind.Text ? "[Filterable]" : "[Filterable] and [Sortable]";

    /// <summary>By this manifest alone.</summary>
    private bool _indexesText;

    /// <summary>The field names its keyed singletons (<see cref="ContentTypeSchema.SingletonKey"/>), so an index holds it.</summary>
    internal void IsSingletonKey() => IndexesText = _indexesText = Kind is FieldKind.Text or FieldKind.Slug;

    /// <summary>What scrubbing puts in a personal value's place, when declared: the applied model's, else this manifest's.</summary>
    public string? PersonalDataPlaceholder { get; private set; }

    /// <summary>Takes in the applied model's rules for the field: those of the <paramref name="applied"/> fields, which hold its values.</summary>
    private void FollowRules(IReadOnlyList<FieldSchema> applied)
    {
        Visibility = applied.Select(f => f.DeclaredVisibility).OfType<Content.VisibilityRule>().Aggregate(DeclaredVisibility, (rule, other) => rule?.And(other) ?? other);
        RequiredPermissions = [.. applied.Select(f => f.Manifest.RequiresPermission).Prepend(Manifest.RequiresPermission).OfType<string>().Distinct(StringComparer.Ordinal)];
        PersonalData = Manifest.PersonalData || applied.Any(f => f.Manifest.PersonalData);
        RequiresTargetLanguage = Manifest.RequiresTargetLanguage || applied.Any(f => f.Manifest.RequiresTargetLanguage);
        IndexesText = _indexesText || (Kind is FieldKind.Text or FieldKind.Slug && applied.Any(f => f._indexesText));
        PersonalDataPlaceholder = applied.Select(f => f.Manifest.PersonalDataPlaceholder).FirstOrDefault(p => p is not null) ?? Manifest.PersonalDataPlaceholder;
        Matched = Manifest.Matched || applied.Any(f => f.Matched);
        MatchedInvariant = Manifest.MatchedInvariant || applied.Any(f => f.MatchedInvariant);
    }

    /// <summary>
    /// Takes in the applied model's rules for each of <paramref name="fields"/>. A field there holds values this model's field
    /// reads when either has the other's key, now or earlier.
    /// </summary>
    internal static void FollowRules(IEnumerable<FieldSchema> fields, IReadOnlyList<FieldSchema>? applied)
    {
        foreach (var field in fields)
        {
            field.FollowRules([.. (applied ?? []).Where(field.SharesValues)]);
        }
    }

    /// <summary>Whether another model's field holds values this one reads, or could have: either has the other's key, now or earlier.</summary>
    internal bool SharesValues(FieldSchema other) => other.Key == Key || other.EarlierKeys.Contains(Key) || EarlierKeys.Contains(other.Key);

    /// <summary>Whether the other field is of the same kind, with the same format and items.</summary>
    internal bool SameKind(FieldSchema other) => Kind == other.Kind && Format == other.Format && Item?.Kind == other.Item?.Kind && Item?.Format == other.Item?.Format;

    /// <summary>
    /// Whether a Query API reader gets the field: every reader when it has no visibility; never with <c>nobody</c> (a
    /// preview's reader included); a preview's reader (who sees every visibility) for groups; else the rule's.
    /// </summary>
    public bool Admits(Query.Reader reader) => Admits(reader, Visibility);

    /// <summary>Whether a reader gets the field by the visibility this manifest declares, whatever the applied model says.</summary>
    internal bool Declares(Query.Reader reader) => Admits(reader, DeclaredVisibility);

    private static bool Admits(Query.Reader reader, Content.VisibilityRule? visibility)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return visibility is not { } rule || reader.SeesAuthoringFields || (!rule.Names.Contains(NobodyName) && (reader.SeesEverything || rule.Admits(reader.Visibility)));
    }

    internal FieldSchema(ManifestField field, string owner)
    {
        Manifest = field;
        Key = field.Key;
        Owner = owner;
        DeclaredVisibility = field.Visibility is { Count: > 0 } names ? Content.VisibilityRule.Of(names) : null;
        Visibility = DeclaredVisibility;
        RequiredPermissions = field.RequiresPermission is { } permission ? [permission] : [];
        PersonalData = field.PersonalData;
        RequiresTargetLanguage = field.RequiresTargetLanguage;
        PersonalDataPlaceholder = field.PersonalDataPlaceholder;
        Kind = field.Kind switch
        {
            "text" => FieldKind.Text,
            "number" => FieldKind.Number,
            "boolean" => FieldKind.Boolean,
            "date" => FieldKind.Date,
            "time" => FieldKind.Time,
            "instant" => FieldKind.Instant,
            "richText" => FieldKind.RichText,
            "slug" => FieldKind.Slug,
            "link" => FieldKind.Link,
            "ref" => FieldKind.Ref,
            "refs" => FieldKind.Refs,
            "asset" => FieldKind.Asset,
            "component" => FieldKind.Component,
            "components" => FieldKind.Components,
            "object" => FieldKind.Object,
            "objects" => FieldKind.Objects,
            "decimal" => FieldKind.Decimal,
            "enum" => FieldKind.Enum,
            "list" => FieldKind.List,
            "geo" => FieldKind.Geo,
            "blob" => FieldKind.Blob,
            "json" => FieldKind.Json,
            _ => throw new InvalidManifestException($"The field '{owner}.{field.Key}' has kind '{field.Kind}', which this version of Aronia doesn't know."),
        };
        IndexesText = _indexesText = Kind is FieldKind.Text or FieldKind.Slug && (field.Filterable || (field.Sortable && Kind != FieldKind.Text));
        if (Kind == FieldKind.Components && field.Matched)
        {
            Matched = true;
        }
        else if (field.Matched)
        {
            throw new InvalidManifestException($"The field '{owner}.{field.Key}' is marked matched, but it is a '{field.Kind}' field rather than a components list.");
        }
        if (RequiresTargetLanguage && Kind is not (FieldKind.Ref or FieldKind.Refs))
        {
            throw new InvalidManifestException($"The field '{owner}.{field.Key}' requires target languages, but it is a '{field.Kind}' field rather than a reference or reference list.");
        }
        MatchedInvariant = field.MatchedInvariant;
        if (Kind == FieldKind.Text && field.Format is not null)
        {
            // [Format] on a text field: a hint for the admin's input, and a check (docs/spec/04-schema.md#editor-and-query-metadata).
            TextFormat = field.Format is TextFormats.Email or TextFormats.Url or TextFormats.Color
                ? field.Format
                : throw new InvalidManifestException($"The text field '{owner}.{field.Key}' has format '{field.Format}', which this version of Aronia doesn't know.");
        }
        Format = Kind == FieldKind.Text ? NumberFormat.None : field.Format switch
        {
            null => NumberFormat.None,
            "int32" => NumberFormat.Int32,
            "int64" => NumberFormat.Int64,
            "float64" => NumberFormat.Float64,
            _ => throw new InvalidManifestException($"The field '{owner}.{field.Key}' has format '{field.Format}', which this version of Aronia doesn't know."),
        };
        if (Kind == FieldKind.Number && Format == NumberFormat.None)
        {
            throw new InvalidManifestException($"The number field '{owner}.{field.Key}' has no format.");
        }
        Targets = field.Targets ?? [];
        Components = field.Components ?? [];
        // An optional package reference may have no target type in the site's model: it stays with no targets and
        // refuses every value. A required one can never be satisfied.
        if (Kind is FieldKind.Ref or FieldKind.Refs or FieldKind.Asset && Targets.Count == 0 && field.Required)
        {
            throw new InvalidManifestException($"The required reference field '{owner}.{field.Key}' has no targets.");
        }
        if (Kind is FieldKind.Component or FieldKind.Components && Components.Count == 0)
        {
            throw new InvalidManifestException($"The component field '{owner}.{field.Key}' allows no component types.");
        }
        if (Kind is FieldKind.Object or FieldKind.Objects && field.Object is null)
        {
            throw new InvalidManifestException($"The object field '{owner}.{field.Key}' names no object type.");
        }
        if (Kind == FieldKind.Enum && field.Enum is null)
        {
            throw new InvalidManifestException($"The enum field '{owner}.{field.Key}' names no enum type.");
        }
        if (Kind == FieldKind.List)
        {
            var item = field.Item ?? throw new InvalidManifestException($"The list field '{owner}.{field.Key}' has no item kind.");
            // Items are checked like a field of their kind; constraints other than maxItems apply to each item.
            Item = new FieldSchema(new ManifestField
            {
                Key = field.Key,
                Kind = item.Kind,
                Format = item.Format,
                Enum = item.Enum,
                Constraints = field.Constraints is { } c ? c with { MaxItems = null, Unique = false } : null,
            }, owner);
            if (Item.Kind is FieldKind.List or FieldKind.Link or FieldKind.Ref or FieldKind.Refs or FieldKind.Asset or FieldKind.Component or FieldKind.Components
                or FieldKind.Object or FieldKind.RichText or FieldKind.Json)
            {
                throw new InvalidManifestException($"The list field '{owner}.{field.Key}' has items of kind '{item.Kind}'; lists hold primitives.");
            }
        }
    }

    /// <summary>A computed value's shape and rules, parsed as a field.</summary>
    internal FieldSchema(ManifestComputed computed, string owner)
        : this(new ManifestField
        {
            Key = computed.Key, Kind = computed.Kind, Format = computed.Format, Nullable = computed.Nullable, Enum = computed.Enum, Item = computed.Item,
            RequiresPermission = computed.RequiresPermission, PersonalData = computed.PersonalData, Visibility = computed.Visibility,
        }, owner)
    {
    }

    /// <summary>A <c>list</c> field's items, as a field of their kind.</summary>
    public FieldSchema? Item { get; }

    /// <summary>A text field's <c>[Format]</c> (<see cref="TextFormats"/>: <c>email</c>, <c>url</c>, <c>color</c>), or null.</summary>
    public string? TextFormat { get; }

    /// <summary>The custom admin editor's key (<c>[Editor("extension/editor")]</c>), or null for the built-in editor.</summary>
    public string? Editor => Manifest.Editor;

    /// <summary>An <c>enum</c> field's (or a list of enums' items') allowed keys.</summary>
    public IReadOnlyList<string> EnumValues { get; internal set; } = [];

    /// <summary>
    /// An <c>enum</c> field's (or a list of enums' items') renamed members: each earlier key (<c>[RenamedFrom]</c>) by the
    /// current key it reads as. Stored values are read, and input is normalised, through it.
    /// </summary>
    public IReadOnlyDictionary<string, string> EnumRenames { get; internal set; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The enum an enum field (or a list's item) is of, as the manifest declares it.</summary>
    internal ManifestEnum DeclaredEnum => Schema!.Manifest.Enums!.First(e => e.Name == Manifest.Enum);

    /// <summary>The member renames the manifest itself declares; <see cref="EnumRenames"/> adds the key history's.</summary>
    internal IReadOnlyDictionary<string, string> DeclaredEnumRenames { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The schema the field belongs to (for component types inside values); set once the schema is built.</summary>
    internal ContentSchema? Schema { get; set; }

    /// <summary>
    /// A stored value read in the current shape: renamed enum members become their current keys, in lists, plain
    /// objects and components (rich text's included) too. Returns the value itself when nothing needs renaming.
    /// </summary>
    public JsonNode? UpgradeValue(JsonNode? value)
    {
        if (value is null || Schema is not { NeedsValueUpgrade: true } schema)
        {
            return value;
        }
        switch (Kind)
        {
            case FieldKind.Enum when value is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String &&
                EnumRenames.TryGetValue(v.GetValue<string>(), out var current):
                return JsonValue.Create(current);
            case FieldKind.List when value is JsonArray items && Item is { Kind: FieldKind.Enum } item && item.EnumRenames.Count > 0:
                return new JsonArray([.. items.Select(i => item.UpgradeValue(i?.DeepClone()))]);
            case FieldKind.Object when value is JsonObject obj && Object is { } objectSchema:
                return UpgradeFields(objectSchema, obj);
            case FieldKind.Objects when value is JsonArray objects && Object is { } itemSchema:
                return new JsonArray([.. objects.Select(i => i is JsonObject item && item["fields"] is JsonObject fields
                    ? new JsonObject { ["key"] = item["key"]?.DeepClone(), ["fields"] = UpgradeFields(itemSchema, fields) }
                    : i?.DeepClone())]);
            case FieldKind.Component when value is JsonObject component:
                return UpgradeComponent(schema, component);
            case FieldKind.Components when value is JsonArray list:
                return new JsonArray([.. list.Select(i => i is JsonObject c ? UpgradeComponent(schema, c) : i?.DeepClone())]);
            case FieldKind.RichText when Components.Count > 0 && value is JsonObject doc && Content.ValueWalker.RichTextComponents(doc, "").Any():
            {
                var result = (JsonObject)doc.DeepClone();
                foreach (var (attrs, _, _) in Content.ValueWalker.RichTextComponents(result, "").ToList())
                {
                    attrs.Parent!["attrs"] = UpgradeComponent(schema, attrs);
                }
                return result;
            }
            default:
                return value;
        }
    }

    /// <summary>
    /// A nested value set (a plain object's or a component's fields) in the current shape: values under an earlier key (or,
    /// on an older replica, a newer one) move to the current key, pruned keys go, and keys the manifest doesn't know (a
    /// newer replica's) are carried.
    /// </summary>
    private static JsonObject UpgradeFields(IFieldSet set, JsonObject values)
    {
        var result = new JsonObject();
        foreach (var (key, value) in values)
        {
            if (set.FindField(key) is { } field)
            {
                result[key] = field.UpgradeValue(value?.DeepClone());
            }
            else if (set.Fields.FirstOrDefault(f => f.ReadKeys.Contains(key)) is { } renamed)
            {
                if (renamed.ReadKeys.First(values.ContainsKey) == key)
                {
                    result[renamed.Key] = renamed.UpgradeValue(value?.DeepClone());
                }
            }
            else if (!IsPrunedIn(set, key))
            {
                result[key] = value?.DeepClone();
            }
        }
        return result;
    }

    private static bool IsPrunedIn(IFieldSet set, string key) => set switch
    {
        ContentTypeSchema type => type.IsPrunedKey(key),
        ObjectSchema obj => obj.PrunedKeys.Contains(key),
        PartSchema part => part.Type.IsPrunedKey(key),
        _ => false,
    };

    /// <summary>
    /// An embedded component in the current shape: a renamed component type's earlier key becomes its current one. It is a
    /// component field's value (its type in <c>type</c>) or a rich-text node's attrs (<c>componentType</c>).
    /// </summary>
    private static JsonObject UpgradeComponent(ContentSchema schema, JsonObject component)
    {
        var result = (JsonObject)component.DeepClone();
        var typeKey = component.ContainsKey("componentType") ? "componentType" : "type";
        if ((string?)component[typeKey] is { } type && schema.FindTypeOrAlias(type) is { IsComponent: true } componentType)
        {
            result[typeKey] = componentType.Key;
            if (component["fields"] is JsonObject fields)
            {
                result["fields"] = UpgradeFields(componentType, fields);
            }
        }
        return result;
    }

    public ManifestField Manifest { get; }

    public string Key { get; }

    /// <summary>Earlier keys the code declares (<c>[RenamedFrom]</c>): served as deprecated aliases while the attribute stays.</summary>
    public IReadOnlyList<string> RenamedFrom => Manifest.RenamedFrom ?? [];

    private IReadOnlyList<string>? _earlierKeys;
    private IReadOnlyList<string> _newerKeys = [];
    private IReadOnlySet<string> _takenKeys = new HashSet<string>();
    private string[]? _readKeys;

    /// <summary>
    /// Every earlier key the field goes by: <see cref="RenamedFrom"/> and the key history's renames (<see cref="SchemaHistory"/>), which
    /// outlive the attribute. Never one that is another field's, nor one the history gives to another.
    /// </summary>
    public IReadOnlyList<string> EarlierKeys
    {
        get => _earlierKeys ?? RenamedFrom;
        internal set
        {
            _earlierKeys = value;
            _readKeys = null;
        }
    }

    /// <summary>
    /// On a replica running an older manifest beside a newer one (a rolling deploy): the keys the newer manifest renamed
    /// this field to. Values stored under them read as this field, and writes to it are refused, so the older code can't
    /// leave a stale value under its own key.
    /// </summary>
    public IReadOnlyList<string> NewerKeys
    {
        get => _newerKeys;
        internal set
        {
            _newerKeys = value;
            _readKeys = null;
        }
    }

    /// <summary>
    /// The key stored documents hold this field's value under: <see cref="Key"/>, or the key the applied model renamed
    /// it to on a host running an older manifest.
    /// </summary>
    public string AppliedKey => NewerKeys.Count > 0 ? NewerKeys[0] : Key;

    /// <summary>A retired field: still read and served, but read-only.</summary>
    public bool Retired => Manifest.Retired;

    /// <summary>
    /// The earlier keys what is stored under isn't this field's: those of a field pruned since, though <see cref="RenamedFrom"/> still names them, and
    /// on a host running an older model than the applied one those that are another field's in that model.
    /// </summary>
    internal IReadOnlySet<string> TakenKeys
    {
        get => _takenKeys;
        set
        {
            _takenKeys = value;
            _readKeys = null;
        }
    }

    /// <summary>
    /// The keys, other than the <see cref="ReadKeys"/>, that older versions hold values of this field under, as they were written: another field has the
    /// key now, and <see cref="SchemaHistory.Rekey(ContentTypeSchema, JsonObject, string)"/> gives them back.
    /// </summary>
    internal IReadOnlyList<string> MovedKeys { get; set; } = [];

    /// <summary>Every key a version can hold a value of this field under, as it was written.</summary>
    internal IEnumerable<string> VersionKeys => ReadKeys.Concat(MovedKeys);

    /// <summary>Whether input and selections may call the field <paramref name="key"/>: its key, or an earlier or newer one.</summary>
    internal bool GoesBy(string key) => key == Key || NewerKeys.Contains(key) || EarlierKeys.Contains(key);

    /// <summary>The keys a stored value of this field may be under, in order of preference.</summary>
    public IReadOnlyList<string> ReadKeys => _readKeys ??= BuildReadKeys();

    private string[] BuildReadKeys()
    {
        var keys = new List<string>(1 + NewerKeys.Count + EarlierKeys.Count) { Key };
        keys.AddRange(NewerKeys);
        foreach (var key in EarlierKeys)
        {
            if (!TakenKeys.Contains(key))
            {
                keys.Add(key);
            }
        }
        return [.. keys];
    }

    /// <summary>
    /// Whether this field's rules (who may read it, whether it is personal) go for values under <paramref name="key"/>: its key, or an earlier or newer one
    /// that isn't another field's own in its set. Also one of a field pruned since (<see cref="TakenKeys"/>), which what was stored elsewhere can still name.
    /// </summary>
    internal bool IsReadFrom(string key, IFieldSet set) => GoesBy(key) && (key == Key || set.FindField(key) is null);

    /// <summary>The stored value of this field in <paramref name="stored"/>, under its key or an earlier (or newer) one.</summary>
    public bool TryRead(JsonObject? stored, out JsonNode? value)
    {
        if (stored is not null)
        {
            foreach (var key in ReadKeys)
            {
                if (stored.TryGetPropertyValue(key, out value))
                {
                    return true;
                }
            }
        }
        value = null;
        return false;
    }

    /// <summary>The key <see cref="TryRead"/> finds the field's stored value under in <paramref name="stored"/>, or null when it has none.</summary>
    internal string? StoredKey(JsonObject stored)
    {
        foreach (var key in ReadKeys)
        {
            if (stored.ContainsKey(key))
            {
                return key;
            }
        }
        return null;
    }

    /// <summary>Whether <paramref name="test"/> holds for the field or a field of the plain objects its values are made of, at any depth.</summary>
    internal bool HoldsAny(Func<FieldSchema, bool> test)
    {
        if (test(this))
        {
            return true;
        }
        if (Object is null)
        {
            return false;
        }
        var met = new HashSet<ObjectSchema> { Object };
        var open = new Stack<ObjectSchema>(met);
        while (open.TryPop(out var next))
        {
            foreach (var field in next.Fields)
            {
                if (test(field))
                {
                    return true;
                }
                if (field.Object is { } inner && met.Add(inner))
                {
                    open.Push(inner);
                }
            }
        }
        return false;
    }

    /// <summary>The type or object that declares the field, for messages.</summary>
    public string Owner { get; }

    public FieldKind Kind { get; }

    /// <summary>
    /// Whether queries sort this field by its stored sort key (<c>sort_keys</c>) instead of its value: a <c>[Sortable]</c>
    /// text field. One rule, asked wherever keys are written, queried, planned and checked (docs/spec/05-storage.md#sort-keys-497).
    /// </summary>
    public bool SortsByKey => Kind == FieldKind.Text && Manifest.Sortable;

    public NumberFormat Format { get; }

    /// <summary>Must have a non-empty value to publish. A retired field is never required: it can't be written.</summary>
    public bool Required => Manifest.Required && !Manifest.Retired;

    /// <summary>May be null in published content.</summary>
    public bool Nullable => Manifest.Nullable;

    /// <summary>One value per locale (stored in variants), or one shared by all locales (the invariant part).</summary>
    public bool Localized => Manifest.Localized;

    /// <summary>
    /// Whether this components field is marked <c>[Matched]</c> (a matched list of its own), or follows the applied
    /// model when a host runs an older one. Nested lists ask <see cref="IsMatchedList"/> with their context instead.
    /// </summary>
    public bool Matched { get; private set; }

    /// <summary>
    /// Whether this item field is marked <c>[Invariant]</c> (the same in every language of a matched list), or follows
    /// the applied model when a host runs an older one. Ask <see cref="IsItemInvariant"/> with the item's context.
    /// </summary>
    public bool MatchedInvariant { get; private set; }

    /// <summary>
    /// Whether this field is a matched list where its values sit: a localized <c>[Matched]</c> components list on an
    /// entry's own fields, or any component list or list of plain objects inside a matched item
    /// (docs/spec/03-content-model.md#components). A standalone component's <c>[Matched]</c> does not count when it is
    /// embedded; an invariant value has no matched list of its own.
    /// </summary>
    public bool IsMatchedList(MatchedContext context) => context switch
    {
        MatchedContext.Entry => Kind == FieldKind.Components && Matched && Localized,
        MatchedContext.MatchedItem => !MatchedInvariant && (Kind is FieldKind.Components or FieldKind.Objects),
        _ => false,
    };

    /// <summary>
    /// Whether this field is the same in every language where it sits: its own <c>[Invariant]</c> inside a matched item, or
    /// every field inside an invariant value.
    /// </summary>
    public bool IsItemInvariant(MatchedContext context) => context switch
    {
        MatchedContext.Invariant => true,
        MatchedContext.MatchedItem => MatchedInvariant,
        _ => false,
    };

    /// <summary>
    /// The context of values inside this field, given the context of the field's own values. A matched list starts
    /// matched items, a field marked <c>[Invariant]</c> in a matched item starts an invariant value, components inside
    /// rich text are embedded (not matched), and an invariant value keeps everything inside it invariant.
    /// </summary>
    public MatchedContext ChildContext(MatchedContext context) => context switch
    {
        MatchedContext.Invariant => MatchedContext.Invariant,
        MatchedContext.Entry => !Localized ? MatchedContext.Invariant
            : IsMatchedList(MatchedContext.Entry) ? MatchedContext.MatchedItem
            : MatchedContext.Embedded,
        MatchedContext.MatchedItem => MatchedInvariant ? MatchedContext.Invariant
            : Kind == FieldKind.RichText ? MatchedContext.Embedded
            : MatchedContext.MatchedItem,
        _ => MatchedContext.Embedded,
    };

    public bool BuiltIn => Manifest.BuiltIn;

    public ManifestConstraints Constraints => Manifest.Constraints ?? ManifestConstraints.None;

    /// <summary>The type keys a <c>ref</c>, <c>refs</c> or <c>asset</c> field may point to.</summary>
    public IReadOnlyList<string> Targets { get; }

    /// <summary>The component type keys a <c>component</c> or <c>components</c> field allows.</summary>
    public IReadOnlyList<string> Components { get; }

    /// <summary>The plain object type of an <c>object</c> field.</summary>
    public ObjectSchema? Object { get; internal set; }

    public bool IsList => Kind is FieldKind.Refs or FieldKind.Components or FieldKind.List or FieldKind.Objects;

    /// <summary>The value a field takes when nothing set it: the manifest default, or null.</summary>
    public JsonNode? CreateDefault() => Manifest.Default?.DeepClone() ?? (IsList ? new JsonArray() : null);

    /// <summary>Whether a draft may hold null: the field is nullable, or required (drafts may be incomplete).</summary>
    public bool AcceptsNull => Nullable || Required || Manifest.Default is null;
}

/// <summary>A set of fields: a content type, a component type, a plain object, or one part of a content type.</summary>
public interface IFieldSet
{
    IReadOnlyList<FieldSchema> Fields { get; }

    FieldSchema? FindField(string key);
}

internal static class FieldSets
{
    /// <summary>Every field the set's values in a document are of: a content type's computed values too (<see cref="ContentTypeSchema.DocumentFields"/>).</summary>
    public static IReadOnlyList<FieldSchema> DocumentFields(this IFieldSet set) => set is ContentTypeSchema type ? type.DocumentFields : set.Fields;

    /// <summary>
    /// The field of a <paramref name="previous"/> version of the set whose values <paramref name="field"/> takes over: the one under its
    /// key, else the first it was renamed from (<c>[RenamedFrom]</c>) that no field of the set has as its key. Null for an added field.
    /// </summary>
    public static FieldSchema? EarlierField(this IFieldSet set, FieldSchema field, IFieldSet previous) =>
        previous.FindField(field.Key) ?? field.RenamedFrom.Where(k => set.FindField(k) is null).Select(previous.FindField).FirstOrDefault(f => f is not null);

    /// <summary>Stored values in the set's shape, in schema order, of the fields <paramref name="keys"/> names alone: the others aren't copied.</summary>
    internal static JsonObject UpgradeOnly(this IFieldSet set, JsonObject? stored, IReadOnlyCollection<string> keys)
    {
        var result = new JsonObject();
        foreach (var field in set.Fields.Where(f => keys.Contains(f.Key)))
        {
            result[field.Key] = field.TryRead(stored, out var value) ? field.UpgradeValue(value?.DeepClone()) : field.CreateDefault();
        }
        return result;
    }

    /// <summary>The keys of the fields of another set that this one has no field for, nor one renamed from it.</summary>
    public static IEnumerable<string> Lacks(this IFieldSet set, IFieldSet other) =>
        other.Fields.Select(f => f.Key).Where(k => set.FindField(k) is null && !set.Fields.Any(f => f.RenamedFrom.Contains(k)));
}

/// <summary>A plain object type (a record with fields and no type key), parsed from the manifest.</summary>
public sealed class ObjectSchema : IFieldSet
{
    /// <summary>Every key a stored value of the type may have: its fields', their earlier ones and those pruned.</summary>
    internal IEnumerable<string> StoredKeys => Fields.SelectMany(f => f.VersionKeys).Concat(PrunedKeys).Distinct(StringComparer.Ordinal);

    private readonly Dictionary<string, FieldSchema> _fieldsByKey;

    internal ObjectSchema(ManifestObject obj)
    {
        Name = obj.Name;
        Fields = [.. (obj.Fields ?? []).Select(f => new FieldSchema(f, obj.Name))];
        _fieldsByKey = Fields.ToDictionary(f => f.Key, StringComparer.Ordinal);
    }

    public string Name { get; }

    public IReadOnlyList<FieldSchema> Fields { get; }

    public FieldSchema? FindField(string key) => _fieldsByKey.GetValueOrDefault(key);

    /// <summary>On a host running an older model than the applied one: the applied model's object types whose values this one reads.</summary>
    internal IReadOnlyList<ObjectSchema> Applied { get; set; } = [];

    /// <summary>Field keys the key history says were pruned: their stored values are dropped when read and written.</summary>
    public IReadOnlySet<string> PrunedKeys { get; internal set; } = new HashSet<string>();
}

/// <summary>
/// One part of a content type: the invariant part (fields shared by every locale) or a variant (the localized fields,
/// one value per locale). A type without localized fields keeps every field in its invariant part and has no variants.
/// </summary>
public sealed class PartSchema : IFieldSet
{
    private readonly Dictionary<string, FieldSchema> _fieldsByKey;

    internal PartSchema(ContentTypeSchema type, bool invariant, IReadOnlyList<FieldSchema> fields)
    {
        Type = type;
        IsInvariant = invariant;
        Fields = fields;
        _fieldsByKey = fields.ToDictionary(f => f.Key, StringComparer.Ordinal);
    }

    public ContentTypeSchema Type { get; }

    public bool IsInvariant { get; }

    public IReadOnlyList<FieldSchema> Fields { get; }

    public FieldSchema? FindField(string key) => _fieldsByKey.GetValueOrDefault(key);

    /// <summary>A full snapshot of this part with every field at its default.</summary>
    public JsonObject CreateDefaults()
    {
        var result = new JsonObject();
        foreach (var field in Fields)
        {
            result[field.Key] = field.CreateDefault();
        }
        return result;
    }

    /// <summary>
    /// Brings stored values to this part's shape for reading: every field present in schema order, missing ones at
    /// their default. Keys the type doesn't know are left out of the read, never out of storage (see <see cref="Carry"/>).
    /// </summary>
    public JsonObject Upgrade(JsonObject? stored)
    {
        var result = new JsonObject();
        foreach (var field in Fields)
        {
            result[field.Key] = field.TryRead(stored, out var value)
                ? field.UpgradeValue(value?.DeepClone())
                : field.CreateDefault();
        }
        return result;
    }

    /// <summary>
    /// What <see cref="Upgrade"/> gives, taking the values out of <paramref name="stored"/> instead of copying them: for a
    /// reader that parsed the stored values for this read and drops them after.
    /// </summary>
    internal JsonObject UpgradeTaking(JsonObject stored)
    {
        var keys = new string?[Fields.Count];
        var reads = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < Fields.Count; i++)
        {
            if (Fields[i].StoredKey(stored) is { } key)
            {
                keys[i] = key;
                reads[key] = reads.GetValueOrDefault(key) + 1;
            }
        }
        var result = new JsonObject();
        for (var i = 0; i < Fields.Count; i++)
        {
            var field = Fields[i];
            if (keys[i] is not { } key)
            {
                result[field.Key] = field.CreateDefault();
                continue;
            }
            var value = stored[key];
            if (reads[key] == 1)
            {
                stored.Remove(key);
                result[field.Key] = field.UpgradeValue(value);
            }
            else
            {
                result[field.Key] = field.UpgradeValue(value?.DeepClone());
            }
        }
        return result;
    }

    /// <summary>
    /// <paramref name="known"/> (values for this part's fields) plus every key of <paramref name="stored"/> that the
    /// type doesn't know. A replica running an older manifest beside a newer one must never erase the newer fields'
    /// values when it writes.
    /// </summary>
    public JsonObject Carry(JsonObject known, JsonObject? stored)
    {
        var result = (JsonObject)known.DeepClone();
        CarryInto(result, stored);
        return result;
    }

    /// <summary><see cref="Carry"/> into an object the caller owns and doesn't need unchanged.</summary>
    public void CarryInto(JsonObject result, JsonObject? stored)
    {
        foreach (var (key, value) in stored ?? [])
        {
            if (!result.ContainsKey(key) && Carries(key))
            {
                result[key] = value?.DeepClone();
            }
        }
    }

    /// <summary>
    /// Whether a write keeps what is stored under <paramref name="key"/> beside the part's fields. Unknown keys are carried; so is a localized
    /// field's value in the invariant part, written before the field was localized: variants that haven't set their own read it. A renamed
    /// field's value is written under its current key; the earlier key goes, and so do pruned fields' values.
    /// </summary>
    internal bool Carries(string key) =>
        !Type.IsEarlierKey(key) && !Type.IsPrunedKey(key) && (Type.FindField(key) is not { } field || (IsInvariant && field.Localized));

    /// <summary>Whether stored values hold keys the type doesn't know.</summary>
    public bool HasUnknown(JsonObject stored) => stored.Any(p => Type.IsUnknownKey(p.Key));

    /// <summary>The fields whose values differ between two snapshots of this part, in schema order.</summary>
    public List<string> ChangedFields(JsonObject draft, JsonObject baseFields) =>
        [.. Fields.Where(f => !JsonNode.DeepEquals(draft[f.Key], baseFields[f.Key])).Select(f => f.Key)];

    /// <summary>
    /// The fields whose values differ between <paramref name="draft"/> and stored values, read field by field:
    /// <see cref="ChangedFields(JsonObject, JsonObject)"/> without building the whole upgraded base.
    /// </summary>
    public List<string> ChangedFrom(JsonObject draft, JsonObject? stored)
    {
        var changed = new List<string>();
        foreach (var field in Fields)
        {
            var value = field.TryRead(stored, out var storedValue) ? field.UpgradeValue(storedValue) : field.CreateDefault();
            if (!Content.Drafts.SameValue(draft[field.Key], value))
            {
                changed.Add(field.Key);
            }
        }
        return changed;
    }
}

/// <summary>A content type (or a component type) as the domain core uses it, parsed from the manifest.</summary>
public sealed class ContentTypeSchema : IFieldSet
{
    private readonly Dictionary<string, FieldSchema> _fieldsByKey;

    internal ContentTypeSchema(ManifestType type)
    {
        Manifest = type;
        Kind = type.Kind switch
        {
            "page" => ContentTypeKind.Page,
            "entry" => ContentTypeKind.Entry,
            "component" => ContentTypeKind.Component,
            "asset" => ContentTypeKind.Asset,
            _ => throw new InvalidManifestException($"The type '{type.Key}' has kind '{type.Kind}', which this version of Aronia doesn't know."),
        };
        Fields = [.. (type.Fields ?? []).Select(f => new FieldSchema(f, type.Key))];
        _fieldsByKey = Fields.ToDictionary(f => f.Key, StringComparer.Ordinal);
        if (type.SingletonKey is { } singletonKey)
        {
            FindField(singletonKey)?.IsSingletonKey();
        }
        Computed = [.. (type.Computed ?? []).Select(c => new FieldSchema(c, type.Key))];
        DocumentFields = Computed.Count == 0 ? Fields : [.. Fields, .. Computed];
        if (Kind == ContentTypeKind.Page)
        {
            Route = RouteSchema.Parse(type.Key, type.Route?.Tokens is { Count: > 0 } tokens ? tokens : ["parent", "slug"]);
        }
        if (Kind == ContentTypeKind.Component && !Standalone && Fields.Any(f => f.Localized))
        {
            throw new InvalidManifestException($"The component type '{type.Key}' has localized fields, but only a standalone component type (which can be an entry) is localized.");
        }
        Invariant = new PartSchema(this, invariant: true, [.. Fields.Where(f => !f.Localized)]);
        Variant = new PartSchema(this, invariant: false, [.. Fields.Where(f => f.Localized)]);
    }

    public ManifestType Manifest { get; }

    /// <summary>The schema the type belongs to.</summary>
    internal ContentSchema? Schema { get; set; }

    public string Key => Manifest.Key;

    /// <summary>Earlier keys of the type (<c>[RenamedFrom]</c>).</summary>
    public IReadOnlyList<string> RenamedFrom => Manifest.RenamedFrom ?? [];

    /// <summary>A retired type: its entries are served, but no new ones are created.</summary>
    public bool Retired => Manifest.Retired;

    /// <summary>
    /// The type's minimum visibility (<c>[Visibility]</c>), a level above each of its entries: an entry narrows it, never
    /// widens it (docs/spec/09-security.md#visibility-m20). Public when the type declares none.
    /// </summary>
    public Content.VisibilityRule MinimumVisibility => _minimum ??= Manifest.Visibility is { Count: > 0 } names ? Content.VisibilityRule.Of(names) : Content.VisibilityRule.Public;

    private Content.VisibilityRule? _minimum;

    private volatile Dictionary<string, FieldSchema>? _aliases;

    /// <summary>The non-current keys of the type's fields, each to the first field that reads it.</summary>
    private Dictionary<string, FieldSchema> Aliases
    {
        get
        {
            if (_aliases is { } aliases)
            {
                return aliases;
            }
            aliases = new Dictionary<string, FieldSchema>(StringComparer.Ordinal);
            foreach (var each in Fields)
            {
                foreach (var key in each.ReadKeys)
                {
                    if (key != each.Key)
                    {
                        aliases.TryAdd(key, each);
                    }
                }
            }
            return _aliases = aliases;
        }
    }

    internal void InvalidateAliases() => _aliases = null;

    /// <summary>Whether <paramref name="key"/> is an earlier key of one of the type's fields (and not a field itself).</summary>
    public bool IsEarlierKey(string key) => FindField(key) is null && Aliases.ContainsKey(key);

    /// <summary>The field an earlier key (or, on an older replica, a newer key) reads as.</summary>
    public FieldSchema? FindByAlias(string key) => FindField(key) ?? Aliases.GetValueOrDefault(key);

    /// <summary>Field keys the key history says were pruned from the type.</summary>
    public IReadOnlySet<string> PrunedKeys { get; internal set; } = new HashSet<string>();

    /// <summary>Whether <paramref name="key"/> is a pruned field's key (and not a field now): its stored values are dropped.</summary>
    public bool IsPrunedKey(string key) => PrunedKeys.Contains(key) && FindField(key) is null;

    /// <summary>
    /// Whether stored values under <paramref name="key"/> belong to a field this manifest doesn't know (a newer replica's),
    /// so writes carry them: not a field, an earlier key or a pruned key.
    /// </summary>
    public bool IsUnknownKey(string key) => FindField(key) is null && !Aliases.ContainsKey(key) && !IsPrunedKey(key);

    public ContentTypeKind Kind { get; }

    public bool IsPage => Kind == ContentTypeKind.Page;

    /// <summary>A page type's route pattern; null for other types.</summary>
    public RouteSchema? Route { get; }

    /// <summary>A page placed in its site's tree (its pattern uses <c>.Parent()</c>).</summary>
    public bool IsTreePage => Route is { IsTree: true };

    /// <summary>Exactly one entry of the type per site (per value of <see cref="SingletonKey"/> when it has one).</summary>
    public bool IsSingleton => Manifest.Singleton;

    /// <summary>The field whose value names a keyed singleton within its site (a menu's <c>key</c>).</summary>
    public string? SingletonKey => Manifest.SingletonKey;

    /// <summary>The built-in redirect type: each published entry is a manual redirect route.</summary>
    public bool IsRedirect => Manifest.Redirects;

    /// <summary>Entries of the type belong to a site: pages, singletons and redirects.</summary>
    public bool SiteScoped => IsPage || IsSingleton || IsRedirect;

    /// <summary>
    /// Whether an entry of the type may belong to no site (a shared entry): not <see cref="SiteScoped"/>, and not limited to
    /// some sites (<c>[AllowedIn]</c>). <c>entries.create</c> refuses an entry without a site otherwise, and
    /// <c>access.mine</c>'s <c>unsited</c> lists the types this allows.
    /// </summary>
    public bool MayBelongToNoSite => !SiteScoped && AllowedSites is null;

    /// <summary>Whether an entry of the type may belong to <paramref name="site"/> (<c>[AllowedIn]</c>).</summary>
    public bool AllowedIn(string site) => AllowedSites is null || AllowedSites.Contains(site, StringComparer.Ordinal);

    public bool IsComponent => Kind == ContentTypeKind.Component;

    /// <summary>A component type that may also exist as a shared entry.</summary>
    public bool Standalone => Manifest.Standalone;

    /// <summary>
    /// Whether the model lets a shared entry of this component type hold itself: a field allows the type, its own or one of a component or
    /// object in it, at any depth. Publishing refuses content that does (<c>Publishing.FindHoldingThemselvesAsync</c>).
    /// </summary>
    public bool MayHoldItself { get; internal set; }

    /// <summary>Whether entries of this type can exist: pages, entries, assets and standalone component types.</summary>
    public bool CanBeEntry => Kind != ContentTypeKind.Component || Standalone;

    public string? TitleField => Manifest.TitleField;

    /// <summary>
    /// The fields an entry's title (<c>sys.title</c>) is read from, in order: the <c>[Title]</c> field alone, else every
    /// text field that isn't retired and that every reader gets (no <c>[Visibility]</c>, no <c>[RequiresPermission]</c>),
    /// in the type's order; none for an asset type (an asset without a title goes by its file's name). The title is the first of them with a value that isn't blank (<c>EntryLoader.Title</c>); the
    /// admin's <c>titleOf</c> applies the same rule, and tests/fixtures/titles holds both to it.
    /// </summary>
    public IReadOnlyList<string> TitleFields => _titleFields ??= TitleFieldsBy(f => f.Visibility is null && f.RequiredPermissions.Count == 0);

    private IReadOnlyList<string>? _titleFields;

    /// <summary>The <see cref="TitleFields"/> by what this manifest declares, whatever model the database has applied: what a schema plan compares.</summary>
    internal IReadOnlyList<string> DeclaredTitleFields => TitleFieldsBy(f => f.DeclaredVisibility is null && f.Manifest.RequiresPermission is null);

    private IReadOnlyList<string> TitleFieldsBy(Func<FieldSchema, bool> everyReaderGets) => TitleField is { } title
        ? [title]
        : Manifest.AssetKind is not null ? []
        : [.. Fields.Where(f => f.Kind == FieldKind.Text && !f.Manifest.Retired && everyReaderGets(f)).Select(f => f.Key)];

    /// <summary>Takes in the rules of the applied model's type for each field (and computed value). Null: the applied model has no such type.</summary>
    internal void FollowRules(ContentTypeSchema? applied)
    {
        Applied = applied;
        FieldSchema.FollowRules(DocumentFields, applied?.DocumentFields);
        _titleFields = null;
        _hasMatchedList = null;
        _newerPersonalKeys = [.. (applied?.DocumentFields ?? []).Where(f => f.Manifest.PersonalData).SelectMany(f => f.ReadKeys).Where(k => DocumentFields.All(f => f.Key != k))];
    }

    /// <summary>On a host running an older model than the applied one: that model's type, if it has it.</summary>
    internal ContentTypeSchema? Applied { get; private set; }

    /// <summary>Keys of the applied model's personal-data fields that this model has no field for.</summary>
    private HashSet<string> _newerPersonalKeys = [];

    /// <summary>Whether the type has a field or a computed value with personal data, one only the applied model knows included.</summary>
    public bool HoldsPersonalData => _newerPersonalKeys.Count > 0 || DocumentFields.Any(f => f.PersonalData);

    /// <summary>Whether <paramref name="key"/> is of a field or a computed value with personal data, under an earlier key or one only the applied model knows included.</summary>
    public bool IsPersonal(string key) => _newerPersonalKeys.Contains(key) || DocumentFields.Any(f => f.PersonalData && f.IsReadFrom(key, this));

    public IReadOnlyList<FieldSchema> Fields { get; }

    /// <summary>Values computed from the fields when an entry is published (<c>[Computed]</c>), returned with them.</summary>
    public IReadOnlyList<FieldSchema> Computed { get; }

    /// <summary>
    /// Everything a document of the type has a value of: the <see cref="Fields"/>, then the <see cref="Computed"/> values. What decides who gets
    /// a value goes through these, never the fields alone: a computed value has rules of its own.
    /// </summary>
    public IReadOnlyList<FieldSchema> DocumentFields { get; }

    /// <summary>A taxonomy term type, with a built-in <c>parent</c> reference to another term of its type.</summary>
    public bool IsTerm => Manifest.Term;

    /// <summary>The sites entries of the type may belong to; null for every site.</summary>
    public IReadOnlyList<string>? AllowedSites => Manifest.AllowedSites;

    /// <summary>Whether a page of type <paramref name="child"/> may be a tree child of this page type.</summary>
    public bool AllowsChild(ContentTypeSchema child) =>
        IsTreePage && child.IsTreePage && !Manifest.Leaf && (Manifest.ChildTypes is null || Manifest.ChildTypes.Contains(child.Key)) &&
        (child.Manifest.ParentTypes is null || child.Manifest.ParentTypes.Contains(Key));

    /// <summary>Whether a page of this type may be a site's root page (a parent is required when it declares parent types).</summary>
    public bool AllowsRoot => Manifest.ParentTypes is null;

    /// <summary>Whether the type has variants: some of its fields are localized.</summary>
    public bool HasVariants => Variant.Fields.Count > 0;

    private bool? _hasMatchedList;

    /// <summary>
    /// Whether the type has a matched list of its own, a localized <c>Components&lt;T&gt;</c> field marked <c>[Matched]</c>
    /// (on an older host, in either model): the only shape that starts a matched item, so a type without it pays nothing
    /// for matched lists. Nested lists inside a matched item are reached from one of these.
    /// </summary>
    public bool HasMatchedList => _hasMatchedList ??= Fields.Any(f => f.IsMatchedList(MatchedContext.Entry));

    /// <summary>The invariant part's fields: every field that isn't localized.</summary>
    public PartSchema Invariant { get; }

    /// <summary>A variant's fields: the localized fields. Empty when the type has no variants.</summary>
    public PartSchema Variant { get; }

    public PartSchema Part(bool invariant) => invariant ? Invariant : Variant;

    public FieldSchema? FindField(string key) => _fieldsByKey.GetValueOrDefault(key);

    /// <summary>A full snapshot with every field at its default.</summary>
    public JsonObject CreateDefaults()
    {
        var result = new JsonObject();
        foreach (var field in Fields)
        {
            result[field.Key] = field.CreateDefault();
        }
        return result;
    }

    /// <summary>
    /// Brings stored field values to this type's shape for reading: every field present in schema order, missing ones
    /// at their default.
    /// </summary>
    public JsonObject Upgrade(JsonObject? stored)
    {
        var result = new JsonObject();
        foreach (var field in Fields)
        {
            result[field.Key] = field.TryRead(stored, out var value)
                ? field.UpgradeValue(value?.DeepClone())
                : field.CreateDefault();
        }
        return result;
    }

    /// <summary>
    /// What <see cref="Upgrade"/> gives, taking the values out of <paramref name="stored"/> instead of copying them: for a reader
    /// that parsed the stored values for this read and drops them after (a document can hold megabytes of rich text). A
    /// value that more than one field reads, or that a computed value is kept from (<see cref="Computed"/>), is copied and
    /// stays.
    /// </summary>
    /// <param name="stored">The parsed values.</param>
    /// <param name="asked">The fields the reader goes by; the others are left out and their values stay. Null for every field.</param>
    internal JsonObject UpgradeTaking(JsonObject stored, Func<FieldSchema, bool>? asked = null)
    {
        var keys = new string?[Fields.Count];
        // Only a field read from another key than its own can share a value with another field.
        var moved = false;
        for (var i = 0; i < Fields.Count; i++)
        {
            var field = Fields[i];
            if ((asked is null || asked(field)) && field.StoredKey(stored) is { } key)
            {
                keys[i] = key;
                moved |= key != field.Key;
            }
        }
        var result = new JsonObject();
        for (var i = 0; i < Fields.Count; i++)
        {
            var field = Fields[i];
            if (keys[i] is not { } key)
            {
                if (asked is null || asked(field))
                {
                    result[field.Key] = field.CreateDefault();
                }
                continue;
            }
            var value = stored[key];
            if ((moved && IsShared(keys, key)) || IsComputed(key))
            {
                result[field.Key] = field.UpgradeValue(value?.DeepClone());
            }
            else
            {
                stored.Remove(key);
                result[field.Key] = field.UpgradeValue(value);
            }
        }
        return result;
    }

    private static bool IsShared(string?[] keys, string key) => Array.IndexOf(keys, key) != Array.LastIndexOf(keys, key);

    private bool IsComputed(string key)
    {
        for (var i = 0; i < Computed.Count; i++)
        {
            if (Computed[i].Key == key)
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>The content model as the domain core uses it: types, objects and sites, parsed from one manifest.</summary>
public sealed class ContentSchema
{
    private readonly Dictionary<string, ContentTypeSchema> _types;
    private readonly Dictionary<string, ObjectSchema> _objects;
    private readonly Dictionary<string, SiteDefinition> _sites;
    private readonly Dictionary<(string Site, string Locale), IReadOnlyList<string>> _readingChains;

    private ContentSchema(ManifestDocument manifest, string json, IReadOnlySet<string>? packageTypes = null, IReadOnlySet<string>? packageObjects = null)
    {
        if (manifest.FormatVersion != 1)
        {
            throw new InvalidManifestException($"The manifest has format version {manifest.FormatVersion}; this version of Aronia reads version 1.");
        }
        Manifest = manifest;
        Json = json;
        PackageTypes = packageTypes ?? new HashSet<string>(StringComparer.Ordinal);
        PackageObjectNames = packageObjects ?? new HashSet<string>(StringComparer.Ordinal);
        Objects = [.. (manifest.Objects ?? []).Select(o => new ObjectSchema(o))];
        _objects = Objects.ToDictionary(o => o.Name, StringComparer.Ordinal);
        Types = [.. (manifest.Types ?? []).Select(t => new ContentTypeSchema(t))];
        _types = Types.ToDictionary(t => t.Key, StringComparer.Ordinal);
        var enums = (manifest.Enums ?? []).ToDictionary(e => e.Name, StringComparer.Ordinal);
        foreach (var field in Types.SelectMany(t => t.Fields.Concat(t.Computed)).Concat(Objects.SelectMany(o => o.Fields)))
        {
            field.Schema = this;
            if (field.Item is { } listItem)
            {
                listItem.Schema = this;
            }
            foreach (var withEnum in new[] { field, field.Item }.Where(f => f is { Kind: FieldKind.Enum }))
            {
                var declared = enums.GetValueOrDefault(withEnum!.Manifest.Enum!);
                withEnum.EnumValues = declared?.Values
                    ?? throw new InvalidManifestException($"The field '{field.Owner}.{field.Key}' names the enum '{withEnum.Manifest.Enum}', which the manifest doesn't declare.");
                var renames = declared.Renames();
                withEnum.EnumRenames = renames;
                withEnum.DeclaredEnumRenames = renames;
                HasEnumRenames |= renames.Count > 0;
                if (field.Item == withEnum)
                {
                    field.EnumValues = withEnum.EnumValues;
                }
            }
            if (field.Kind is FieldKind.Object or FieldKind.Objects)
            {
                field.Object = _objects.GetValueOrDefault(field.Manifest.Object!)
                    ?? throw new InvalidManifestException($"The field '{field.Owner}.{field.Key}' names the object type '{field.Manifest.Object}', which the manifest doesn't declare.");
            }
            foreach (var key in field.Components)
            {
                if (_types.GetValueOrDefault(key) is not { IsComponent: true })
                {
                    throw new InvalidManifestException($"The field '{field.Owner}.{field.Key}' allows '{key}', which isn't a component type.");
                }
            }
            foreach (var key in field.Targets)
            {
                if (_types.GetValueOrDefault(key) is not { CanBeEntry: true })
                {
                    throw new InvalidManifestException($"The field '{field.Owner}.{field.Key}' points to '{key}', which isn't an entry type.");
                }
            }
        }
        Sites = [.. (manifest.Sites ?? []).Select(s => new SiteDefinition(
            s.Id,
            s.Locales,
            s.UrlStrategy switch
            {
                "localePrefix" => UrlStrategy.LocalePrefix,
                "localePrefixExceptDefault" => UrlStrategy.LocalePrefixExceptDefault,
                "hostPerLocale" => UrlStrategy.HostPerLocale,
                _ => UrlStrategy.SingleLocale,
            },
            s.Fallbacks)
        {
            FallbackRouting = s.FallbackRouting switch
            {
                "redirect" => FallbackRouting.Redirect,
                "canonical" => FallbackRouting.Canonical,
                _ => FallbackRouting.None,
            },
            FieldFallback = s.FieldFallback,
        })];
        _sites = Sites.ToDictionary(s => s.Id, StringComparer.Ordinal);
        _readingChains = [];
        foreach (var site in Sites)
        {
            foreach (var locale in site.Locales)
            {
                _readingChains[(site.Id, locale)] = ReadingChainOf(site, locale);
            }
        }
        HasFieldRenames = Types.Any(t => t.Fields.Any(f => f.RenamedFrom.Count > 0)) || Objects.Any(o => o.Fields.Any(f => f.RenamedFrom.Count > 0));
        _nestedRenames = Objects.Any(o => o.Fields.Any(f => f.RenamedFrom.Count > 0)) || Types.Any(t => t.IsComponent && t.Fields.Any(f => f.RenamedFrom.Count > 0));
        foreach (var type in Types)
        {
            type.Schema = this;
            type.MayHoldItself = type is { IsComponent: true, Standalone: true } && MayHoldItself(type);
        }
        foreach (var set in Types.Concat<IFieldSet>(Objects))
        {
            foreach (var field in set.Fields.Where(f => f.RenamedFrom.Count > 0))
            {
                field.EarlierKeys = Earlier(field, set, null);
            }
        }
        foreach (var type in Types)
        {
            type.InvalidateAliases();
        }
        _typeAliases = TypeAliases(SchemaHistory.Empty);
    }

    /// <summary>
    /// The locales a reference is resolved in when reading <paramref name="locale"/>: its fallback chain, then the
    /// fallbacks of each locale in turn, until none is new, in first-seen order and without repeats. Cycles end when
    /// every locale of the site is in the list.
    /// </summary>
    private static IReadOnlyList<string> ReadingChainOf(SiteDefinition site, string locale)
    {
        var chain = new List<string> { locale };
        var seen = new HashSet<string>(StringComparer.Ordinal) { locale };
        for (var i = 0; i < chain.Count; i++)
        {
            foreach (var fallback in site.Fallbacks(chain[i]))
            {
                if (seen.Add(fallback))
                {
                    chain.Add(fallback);
                }
            }
        }
        return chain;
    }

    /// <summary>The reading chain of a site and locale, worked out once when the schema is parsed.</summary>
    public IReadOnlyList<string> ReadingChain(SiteDefinition site, string locale) =>
        _readingChains.TryGetValue((site.Id, locale), out var chain) ? chain : [locale];

    /// <summary>The reading chain of a site id (or the first site with the locale, for a shared entry or a site the model doesn't know) and a locale.</summary>
    public IReadOnlyList<string> ReadingChain(string? siteId, string locale)
    {
        var site = (siteId is not null ? FindSite(siteId) : null) ?? Sites.FirstOrDefault(s => s.Locales.Contains(locale));
        return site is null ? [locale] : ReadingChain(site, locale);
    }

    private bool MayHoldItself(ContentTypeSchema type)
    {
        var seen = new HashSet<IFieldSet>();
        var open = new Stack<IFieldSet>([type]);
        while (open.TryPop(out var set))
        {
            foreach (var inner in set.Fields.SelectMany(f => f.Components.Select(key => (IFieldSet?)_types[key]).Append(f.Object)).OfType<IFieldSet>())
            {
                if (inner == type)
                {
                    return true;
                }
                if (seen.Add(inner))
                {
                    open.Push(inner);
                }
            }
        }
        return false;
    }

    private volatile Dictionary<string, ContentTypeSchema> _typeAliases;

    private Dictionary<string, ContentTypeSchema> TypeAliases(SchemaHistory history)
    {
        var aliases = new Dictionary<string, ContentTypeSchema>(StringComparer.Ordinal);
        foreach (var (earlier, current) in history.Data.Types ?? [])
        {
            if (!_types.ContainsKey(earlier) && _types.GetValueOrDefault(current) is { } type)
            {
                aliases[earlier] = type;
            }
        }
        foreach (var type in Types)
        {
            // One the history has as the earlier key of another type is that one's: what is stored under it is of that type.
            foreach (var earlier in type.RenamedFrom.Where(k => !_types.ContainsKey(k) && !aliases.ContainsKey(k)))
            {
                aliases[earlier] = type;
            }
        }
        return aliases;
    }

    /// <summary>
    /// A type by its current key, or by an earlier one (<c>[RenamedFrom]</c>, or the key history's) for input and stored
    /// component values that still name it.
    /// </summary>
    public ContentTypeSchema? FindTypeOrAlias(string key) => FindType(key) ?? _typeAliases.GetValueOrDefault(key);

    public ManifestDocument Manifest { get; }

    /// <summary>The content type keys that come from packages in this model, supplied by the generated content model.</summary>
    internal IReadOnlySet<string> PackageTypes { get; }

    /// <summary>The plain object type names that come from packages in this model.</summary>
    internal IReadOnlySet<string> PackageObjectNames { get; }

    /// <summary>Whether any enum member was renamed, so stored values are read through the renames.</summary>
    public bool HasEnumRenames { get; private set; }

    /// <summary>Whether a field of any type or object has a <c>[RenamedFrom]</c>, so documents carry aliases.</summary>
    internal bool HasFieldRenames { get; }

    /// <summary>
    /// Whether nested values need upgrading when read: renamed enum members, renamed fields of objects and components,
    /// renamed component types, or anything in the key history.
    /// </summary>
    public bool NeedsValueUpgrade => HasEnumRenames || _nestedRenames || _typeAliases.Count > 0 || !History.IsEmpty;

    private readonly bool _nestedRenames;

    /// <summary>The key history of the applied manifests (<see cref="SchemaHistory"/>); empty until the schema is applied.</summary>
    public SchemaHistory History { get; private set; } = SchemaHistory.Empty;

    /// <summary>
    /// The same model, in an object of its own, that reads stored values through <paramref name="history"/> and by no applied
    /// model yet. A schema somebody reads with never changes: <see cref="AttachHistory"/> and <see cref="Follow"/> are for
    /// whoever made the copy, before it goes into a <see cref="SchemaView"/>.
    /// </summary>
    internal ContentSchema With(SchemaHistory history)
    {
        var copy = Parse(Json, PackageTypes, PackageObjectNames);
        copy.AttachHistory(history);
        return copy;
    }

    /// <summary>
    /// Reads stored values through <paramref name="history"/>: earlier keys of fields and component types,
    /// enum member renames, and pruned keys. Called when the schema is applied (and before a plan's actions run), on a copy (<see cref="With"/>).
    /// </summary>
    internal void AttachHistory(SchemaHistory history)
    {
        foreach (var type in Types)
        {
            var renames = history.Data.Fields?.GetValueOrDefault(type.Key);
            foreach (var field in type.Fields)
            {
                field.EarlierKeys = Earlier(field, type, renames);
                field.MovedKeys = history.MovedKeys(type, field.Key);
                field.TakenKeys = Gone(field, history.Data.Pruned?.GetValueOrDefault(type.Key));
            }
            type.PrunedKeys = new HashSet<string>(((IEnumerable<string>?)history.Data.Pruned?.GetValueOrDefault(type.Key)?.Keys ?? []).Where(k => type.FindField(k) is null), StringComparer.Ordinal);
            type.InvalidateAliases();
        }
        foreach (var obj in Objects)
        {
            var renames = history.Data.ObjectFields?.GetValueOrDefault(obj.Name);
            foreach (var field in obj.Fields)
            {
                field.EarlierKeys = Earlier(field, obj, renames);
                field.MovedKeys = history.MovedKeys(obj, field.Key);
                field.TakenKeys = Gone(field, history.Data.ObjectPruned?.GetValueOrDefault(obj.Name));
            }
            obj.PrunedKeys = new HashSet<string>(((IEnumerable<string>?)history.Data.ObjectPruned?.GetValueOrDefault(obj.Name)?.Keys ?? []).Where(k => obj.FindField(k) is null), StringComparer.Ordinal);
        }
        foreach (var (set, field) in Types.SelectMany(t => t.Fields.Concat(t.Computed).Select(f => ((IFieldSet)t, f))).Concat(Objects.SelectMany(o => o.Fields.Select(f => ((IFieldSet)o, f)))))
        {
            foreach (var withEnum in new[] { field, field.Item }.Where(f => f is { Kind: FieldKind.Enum }))
            {
                var merged = withEnum!.DeclaredEnum.Reads(history.EarlierMembers(set, field));
                withEnum.EnumRenames = merged;
                HasEnumRenames |= merged.Count > 0;
            }
        }
        _typeAliases = TypeAliases(history);
        History = history;
    }

    /// <summary>
    /// Reads by the applied model too, on a host whose own is older: values the newer model stores under a renamed field's
    /// new key read as this one's field (an entry type's and a component type's, of any kind), and a field's rules
    /// are both models': a reader gets it when both admit them, changing it takes the permission of each, and it is personal
    /// data when either says so. <paramref name="since"/> is the plan from this model to the applied one. Once, on a copy
    /// (<see cref="With"/>): a host that follows one newer model after another makes a new one each time.
    /// </summary>
    internal void Follow(ContentSchema applied, SchemaPlan since)
    {
        var newer = new Dictionary<(string Type, string Field), string>();
        foreach (var rename in since.Steps.Where(s => s.RenamesField))
        {
            newer[(rename.Type!, rename.From!)] = rename.Field!;
        }
        _applied = applied;
        // A type the newer model added under an earlier key of one of this model's: components that name it are of that one, which this model doesn't know.
        _typeAliases = _typeAliases.Where(a => applied.FindType(a.Key) is null).ToDictionary(StringComparer.Ordinal);
        // The fields' rules first, then the keys a field is read from.
        foreach (var type in Types)
        {
            var theirs = applied.FindTypeOrAlias(type.Key);
            Leave(type, theirs is null ? [] : [theirs]);
            type.FollowRules(theirs);
        }
        MatchObjects(applied);
        foreach (var obj in Objects)
        {
            Leave(obj, obj.Applied);
            // Also where no plan step says so: a permission on a field of an object inside another object has none.
            FieldSchema.FollowRules(obj.Fields, [.. obj.Applied.SelectMany(o => o.Fields)]);
        }
        // The alias caches stay stale until this loop: no code between Leave and here may read IsEarlierKey, FindByAlias or IsUnknownKey on this schema.
        foreach (var type in Types)
        {
            foreach (var field in type.Fields)
            {
                field.NewerKeys = newer.TryGetValue((type.Key, field.Key), out var key) ? [key] : [];
            }
            type.InvalidateAliases();
        }

        // An earlier key of a field that the newer model has a field of its own under: what is stored there now is that field's, so it is carried.
        static void Leave(IFieldSet set, IReadOnlyList<IFieldSet> theirs)
        {
            foreach (var field in set.Fields)
            {
                field.TakenKeys = field.EarlierKeys.Where(k => field.TakenKeys.Contains(k) || theirs.Any(t => t.FindField(k) is not null)).ToHashSet(StringComparer.Ordinal);
            }
        }
    }

    private ContentSchema? _applied;

    /// <summary>The applied model, on a host that follows one newer than its own; else null.</summary>
    internal ContentSchema? Applied => _applied;

    /// <summary>Finds the applied model's object types whose values each of this one's reads (<see cref="MatchObjects(ContentSchema, Func{ContentTypeSchema, ContentTypeSchema}, Func{IFieldSet, FieldSchema, IFieldSet, IEnumerable{FieldSchema}})"/>).</summary>
    private void MatchObjects(ContentSchema applied)
    {
        // Every field that may hold the other's values, in either direction: what the rules of both models are joined over.
        foreach (var (obj, theirs) in MatchObjects(applied, t => t.Applied, (_, field, set) => set.Fields.Where(field.SharesValues)))
        {
            obj.Applied = theirs;
        }
    }

    /// <summary>
    /// The object types of an <paramref name="earlier"/> model that become each of this one's when it is applied over that one: what
    /// a schema plan and the key history go by. More than one when classes become one, and none for a class only new fields hold.
    /// Without <paramref name="byName"/>, only those a field leads from: the ones with values this model's classes read.
    /// </summary>
    internal IReadOnlyDictionary<ObjectSchema, IReadOnlyList<ObjectSchema>> EarlierObjects(ContentSchema earlier, bool byName = true) =>
        MatchObjects(earlier, t => EarlierType(t, earlier), (set, field, previous) => set.EarlierField(field, previous) is { } old ? [old] : [], byName);

    /// <summary>The type of an <paramref name="earlier"/> model that becomes <paramref name="type"/>: under its key, else under one it was renamed from.</summary>
    internal ContentTypeSchema? EarlierType(ContentTypeSchema type, ContentSchema earlier) =>
        earlier.FindType(type.Key) ?? type.RenamedFrom.Where(k => FindType(k) is null).Select(earlier.FindType).FirstOrDefault(t => t is not null);

    /// <summary>
    /// Finds another model's object types for each of this one's: those that hold the values of the fields this one's are
    /// on, whatever they are called there, also inside other objects. A plain object has no key of its own, so nothing else says
    /// which it is: never what its fields look like. One no field leads to goes by its name, unless a field leads from
    /// another to the class of that name.
    /// </summary>
    private Dictionary<ObjectSchema, IReadOnlyList<ObjectSchema>> MatchObjects(ContentSchema others, Func<ContentTypeSchema, ContentTypeSchema?> typeOf,
        Func<IFieldSet, FieldSchema, IFieldSet, IEnumerable<FieldSchema>> fieldsOf, bool byName = true)
    {
        // Lists, so the order is the models': a schema plan's steps (and its hash) follow it.
        var matches = Objects.ToDictionary(o => o, _ => new List<ObjectSchema>());
        foreach (var type in Types)
        {
            if (typeOf(type) is { } other)
            {
                Match(type, other);
            }
        }
        foreach (var obj in byName ? Objects : [])
        {
            if (matches[obj].Count == 0 && others.Objects.FirstOrDefault(o => o.Name == obj.Name) is { } named && !matches.Values.Any(m => m.Contains(named)))
            {
                matches[obj].Add(named);
                Match(obj, named);
            }
        }
        return matches.ToDictionary(m => m.Key, m => (IReadOnlyList<ObjectSchema>)m.Value);

        void Match(IFieldSet mine, IFieldSet theirs)
        {
            foreach (var field in mine.Fields)
            {
                if (field.Object is not { } obj)
                {
                    continue;
                }
                foreach (var other in fieldsOf(mine, field, theirs).Select(f => f.Object).OfType<ObjectSchema>())
                {
                    if (!matches[obj].Contains(other))
                    {
                        matches[obj].Add(other);
                        Match(obj, other);
                    }
                }
            }
        }
    }

    /// <summary>
    /// The minimum visibility of entries of a type, by its key: of one only the applied model has, that model's. (Where the
    /// models differ on a type both have, the stored visibility is the applied one's, and a host on the older one publishes nothing.)
    /// </summary>
    public Content.VisibilityRule MinimumVisibilityOf(string type) =>
        (FindType(type) ?? _applied?.FindType(type))?.MinimumVisibility ?? Content.VisibilityRule.Public;

    private static HashSet<string> Gone(FieldSchema field, Dictionary<string, int>? pruned) => field.EarlierKeys.Where(k => pruned?.ContainsKey(k) == true).ToHashSet(StringComparer.Ordinal);

    private static IReadOnlyList<string> Earlier(FieldSchema field, IFieldSet set, Dictionary<string, string>? renames) =>
        [.. field.RenamedFrom
            // A key the history has as an earlier one of another field was that one's before.
            .Where(k => renames?.GetValueOrDefault(k) is not { } owner || owner == field.Key || set.FindField(owner) is null)
            .Concat((renames ?? []).Where(p => p.Value == field.Key).Select(p => p.Key))
            .Where(k => set.FindField(k) is null).Distinct(StringComparer.Ordinal)];

    /// <summary>The manifest text this schema was parsed from.</summary>
    public string Json { get; }

    public string Hash => Manifest.Hash;

    public IReadOnlyList<ContentTypeSchema> Types { get; }

    public IReadOnlyList<ObjectSchema> Objects { get; }

    public IReadOnlyList<SiteDefinition> Sites { get; }

    public ContentTypeSchema? FindType(string key) => _types.GetValueOrDefault(key);

    public SiteDefinition? FindSite(string id) => _sites.GetValueOrDefault(id);

    /// <summary>The visibility groups the model declares (<c>[assembly: VisibilityGroup]</c>).</summary>
    public IReadOnlySet<string> VisibilityGroups => _groups ??= new HashSet<string>((Manifest.VisibilityGroups ?? []).Select(g => g.Key), StringComparer.Ordinal);

    private HashSet<string>? _groups;

    /// <summary>
    /// Checks an own visibility's names (<c>public</c>, <c>signedIn</c>, or declared groups) and returns it; a name the
    /// model doesn't declare is <c>usage</c>/<c>badInput</c> at <paramref name="pointer"/>.
    /// </summary>
    public Content.VisibilityRule ParseVisibility(IReadOnlyList<string> names, string pointer)
    {
        Content.VisibilityRule rule;
        try
        {
            rule = Content.VisibilityRule.Of(names);
        }
        catch (ArgumentException ex)
        {
            throw Problems.Fail.Usage(Problems.UsageReason.BadInput, ex.Message, "Send [\"public\"], [\"signedIn\"] or the names of visibility groups the model declares.",
                [new Problems.ProblemError(pointer, "badInput", ex.Message)]);
        }
        var unknown = rule.Names.Where(n => n != Content.VisibilityRule.SignedInName && !VisibilityGroups.Contains(n)).ToList();
        if (unknown.Count > 0)
        {
            var declared = VisibilityGroups.Count == 0 ? "The model declares no visibility groups." : $"Declared groups: {string.Join(", ", VisibilityGroups.Order(StringComparer.Ordinal))}.";
            throw Problems.Fail.Usage(Problems.UsageReason.BadInput, $"{string.Join(", ", unknown.Select(u => $"'{u}'"))} isn't a visibility group the model declares.",
                declared + " Declare a group with [assembly: VisibilityGroup(\"name\")].", [new Problems.ProblemError(pointer, "badInput", "Not a declared visibility group")]);
        }
        return rule;
    }

    /// <summary>Every locale of every site, in site order: the locales a shared entry can have variants in.</summary>
    public IReadOnlyList<string> AllLocales => [.. Sites.SelectMany(s => s.Locales).Distinct(StringComparer.Ordinal)];

    public static ContentSchema Parse(string json) => Parse(json, null, null);

    internal static ContentSchema Parse(string json, IReadOnlySet<string>? packageTypes, IReadOnlySet<string>? packageObjects)
    {
        ManifestDocument? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(json, AroniaJson.Context.ManifestDocument);
        }
        catch (JsonException ex)
        {
            throw new InvalidManifestException($"The manifest isn't valid JSON for format version 1: {ex.Message}");
        }
        return new ContentSchema(manifest ?? throw new InvalidManifestException("The manifest is empty."), json, packageTypes, packageObjects);
    }

    public static ContentSchema From(ContentModel model)
    {
        var packages = new Dictionary<Assembly, bool>();
        bool FromPackage(Type type)
        {
            if (!packages.TryGetValue(type.Assembly, out var fromPackage))
            {
                packages[type.Assembly] = fromPackage = type.Assembly.GetCustomAttribute<ContentPackageAttribute>() is not null;
            }
            return fromPackage;
        }
        return Parse(model.ManifestJson,
            model.Types.Where(t => FromPackage(t.ClrType)).Select(t => t.Key).ToHashSet(StringComparer.Ordinal),
            model.PackageObjects.Where(o => FromPackage(o.ClrType)).Select(o => o.ClrType.Name).ToHashSet(StringComparer.Ordinal));
    }
}

public sealed class InvalidManifestException(string message) : Exception(message);
