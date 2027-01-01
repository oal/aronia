using System.Text.Json.Nodes;

namespace Aronia.Schema;

// The schema manifest's wire shape (aronia.schema.json, format version 1). Documented in docs/spec/04-schema.md.
// The generator writes it; the core reads it back from the content model and from schema_revisions. Members a manifest
// may leave out are nullable: the source-generated reader sets an absent init-only member to null, not to its
// initializer, so every reader coalesces.

public sealed record ManifestDocument
{
    public required int FormatVersion { get; init; }
    public required string Hash { get; init; }
    public IReadOnlyList<ManifestSite> Sites { get; init; } = [];
    public IReadOnlyList<ManifestType> Types { get; init; } = [];

    /// <summary>Plain object types (records without a type key), by name. Absent when the model has none.</summary>
    public IReadOnlyList<ManifestObject>? Objects { get; init; }

    /// <summary>Enum types used by fields, by name. Absent when the model has none.</summary>
    public IReadOnlyList<ManifestEnum>? Enums { get; init; }

    /// <summary>Named image presets (<c>[ImagePreset]</c> on the model class), requested in <c>select</c> as <c>hero:card</c>. Absent when the model has none.</summary>
    public IReadOnlyList<ManifestPreset>? Presets { get; init; }

    /// <summary>The interfaces reference and component fields are declared with (<c>Ref&lt;IPage&gt;</c>, <c>Components&lt;ISection&gt;</c>), by name. Absent when there are none.</summary>
    public IReadOnlyList<ManifestInterface>? Interfaces { get; init; }

    /// <summary>The visibility groups the model declares (<c>[assembly: VisibilityGroup]</c>), by key. Absent when it declares none.</summary>
    public IReadOnlyList<ManifestVisibilityGroup>? VisibilityGroups { get; init; }

    /// <summary>
    /// The model's label translations (<c>Labels.{language}.resx</c>), by language and key (<c>article</c>, <c>site:main</c>).
    /// Absent without translations.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Labels { get; init; }

    /// <summary>The key a site's label is translated under (<c>site:main</c>).</summary>
    public static string SiteLabelKey(string site) => "site:" + site;

    /// <summary>A site's label in each language that translates it.</summary>
    public IReadOnlyDictionary<string, string> SiteLabels(string site) =>
        (Labels ?? new Dictionary<string, IReadOnlyDictionary<string, string>>()).Where(l => l.Value.ContainsKey(SiteLabelKey(site)))
            .ToDictionary(l => l.Key, l => l.Value[SiteLabelKey(site)], StringComparer.Ordinal);
}

/// <summary>A visibility group: its key, its label and description when declared, and its earlier keys.</summary>
public sealed record ManifestVisibilityGroup
{
    public required string Key { get; init; }
    public string? Label { get; init; }
    public string? Description { get; init; }

    /// <summary>Earlier keys of the group: a schema plan rewrites stored visibility and read tokens under this one.</summary>
    public IReadOnlyList<string>? RenamedFrom { get; init; }
}

/// <summary>
/// An interface fields are declared with: its C# name, <c>entry</c> or <c>component</c>, the types implementing it, and
/// the fields they all have with the same key and shape (GraphQL makes an entry interface an interface with them, and a
/// component interface a union).
/// </summary>
public sealed record ManifestInterface
{
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public IReadOnlyList<string> Types { get; init; } = [];
    public IReadOnlyList<string> Fields { get; init; } = [];
}

/// <summary>A named image preset: its size, fit and formats (the first is the default).</summary>
public sealed record ManifestPreset
{
    public required string Name { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? Fit { get; init; }

    /// <summary><c>webp</c>, <c>jpeg</c>, <c>png</c>; absent in manifests written before M6 (WebP and JPEG).</summary>
    public IReadOnlyList<string>? Formats { get; init; }
}

public sealed record ManifestEnum
{
    public required string Name { get; init; }

    /// <summary>The members' keys (camelCase names), in declaration order.</summary>
    public required IReadOnlyList<string> Values { get; init; }

    /// <summary>Earlier keys of renamed members (<c>[RenamedFrom]</c>), by current key. Absent when none were renamed.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? RenamedFrom { get; init; }

    /// <summary>The earlier keys that read as a member, with that member's key; not one that is a member itself (again).</summary>
    /// <param name="prefers">Whether an earlier key is a member's that names it, when several do: one renamed away from a key that was another's before. Else the last one's.</param>
    internal Dictionary<string, string> Renames(Func<string, string, bool>? prefers = null)
    {
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (current, earlier) in RenamedFrom ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            foreach (var old in earlier.Where(o => !Values.Contains(o) && !(renames.TryGetValue(o, out var other) && prefers?.Invoke(o, other) == true && !prefers(o, current))))
            {
                renames[old] = current;
            }
        }
        return renames;
    }

    /// <summary>The earlier keys that read as a member, those the enum declares and those the key history recorded for it.</summary>
    internal Dictionary<string, string> Reads(IReadOnlyDictionary<string, string>? recorded)
    {
        var reads = Renames((old, current) => recorded?.GetValueOrDefault(old) == current);
        foreach (var (old, current) in recorded ?? new Dictionary<string, string>())
        {
            if (!Values.Contains(old) && Values.Contains(current))
            {
                reads.TryAdd(old, current);
            }
        }
        return reads;
    }
}

public sealed record ManifestSite
{
    public required string Id { get; init; }
    public required IReadOnlyList<string> Locales { get; init; }
    public required string DefaultLocale { get; init; }
    public required string UrlStrategy { get; init; }

    /// <summary>Each locale's fallback chain (the locales after it). Absent in older manifests: the default locale.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Fallbacks { get; init; }

    /// <summary><c>redirect</c> or <c>canonical</c> routes for locales where only a fallback is live; absent for <c>none</c>.</summary>
    public string? FallbackRouting { get; init; }

    /// <summary>Field fallback for empty optional localized fields (applied when reading, M4).</summary>
    public bool FieldFallback { get; init; }

    /// <summary>The site's name for people (<c>[Display]</c> on its class), when declared; its translations are in the manifest's labels.</summary>
    public string? Label { get; init; }
}

public sealed record ManifestType
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public bool Localized { get; init; }
    public string? TitleField { get; init; }
    public ManifestRoute? Route { get; init; }

    /// <summary>Component types only: may also exist as a shared entry.</summary>
    public bool Standalone { get; init; }

    /// <summary>The plural a listing is named with in GraphQL, when the model gives one (<c>[Entry("person", Plural = "people")]</c>).</summary>
    public string? Plural { get; init; }

    /// <summary>Asset types only: <c>image</c>, <c>video</c>, <c>audio</c> or <c>file</c>.</summary>
    public string? AssetKind { get; init; }

    /// <summary>Pages only, when declared: the page types that may be tree children (<c>[ChildTypes&lt;…&gt;]</c>).</summary>
    public IReadOnlyList<string>? ChildTypes { get; init; }

    /// <summary>Pages only, when declared: the page types that may be the tree parent (<c>[ParentTypes&lt;…&gt;]</c>).</summary>
    public IReadOnlyList<string>? ParentTypes { get; init; }

    /// <summary>Pages only: takes no tree children (<c>[LeafPage]</c>).</summary>
    public bool Leaf { get; init; }

    /// <summary>The sites entries of the type may belong to (<c>[AllowedIn&lt;…&gt;]</c>); absent for every site.</summary>
    public IReadOnlyList<string>? AllowedSites { get; init; }

    /// <summary>A taxonomy term type (<c>ITerm&lt;T&gt;</c>), with a built-in <c>parent</c> reference.</summary>
    public bool Term { get; init; }

    /// <summary>Exactly one entry per site (<c>[Singleton]</c>).</summary>
    public bool Singleton { get; init; }

    /// <summary>A keyed singleton's key field: one entry per site and value of it.</summary>
    public string? SingletonKey { get; init; }

    /// <summary>The built-in redirect type: its published entries are manual redirect routes.</summary>
    public bool Redirects { get; init; }

    /// <summary>Earlier keys of the type (<c>[RenamedFrom]</c>); stored entries are moved to the current key when the plan applies.</summary>
    public IReadOnlyList<string>? RenamedFrom { get; init; }

    /// <summary>A retired type (<c>[Retired]</c>): no new entries; existing ones are still served until it is pruned.</summary>
    public bool Retired { get; init; }

    /// <summary>The type's minimum visibility (<c>[Visibility]</c>): <c>signedIn</c> or group keys, any of which admits a reader. Absent for public.</summary>
    public IReadOnlyList<string>? Visibility { get; init; }

    /// <summary>
    /// Values a new entry starts with (the model's static <c>StartingContent</c> property, docs/spec/03-content-model.md#starting-content):
    /// field values in input wire form, applied by <c>entries.create</c> only to the fields its input leaves out.
    /// Absent when the type declares none.
    /// </summary>
    public JsonObject? StartingContent { get; init; }

    public IReadOnlyList<ManifestField> Fields { get; init; } = [];

    /// <summary>Values computed when the entry is published (<c>[Computed]</c>); absent when the type has none.</summary>
    public IReadOnlyList<ManifestComputed>? Computed { get; init; }
}

/// <summary>A computed value: its key, shape, rules and what the admin shows of it.</summary>
public sealed record ManifestComputed
{
    public required string Key { get; init; }
    public required string Kind { get; init; }
    public string? Format { get; init; }
    public bool Nullable { get; init; }
    public string? Enum { get; init; }
    public ManifestItem? Item { get; init; }

    /// <summary>The permission a webhook's reader needs to get the value (<c>[RequiresPermission&lt;T&gt;]</c>); nobody writes it.</summary>
    public string? RequiresPermission { get; init; }

    /// <summary>The value is personal data (<c>[PersonalData]</c>).</summary>
    public bool PersonalData { get; init; }

    /// <summary>Who reads the value on the Query API (<c>[Visibility]</c>), as a field's (<see cref="ManifestField.Visibility"/>). Absent for every reader.</summary>
    public IReadOnlyList<string>? Visibility { get; init; }

    /// <summary>The value's default label (<c>[Display(Name)]</c>), when declared; translations are in the manifest's labels.</summary>
    public string? Label { get; init; }

    /// <summary>The value's help text (<c>[Display(Description)]</c>), when declared; translations are in the manifest's labels.</summary>
    public string? Description { get; init; }

    /// <summary>The admin's form group (<c>[Display(Group)]</c>), when declared.</summary>
    public string? Group { get; init; }

    /// <summary>The form's order within its type and group (<c>[Display(Order)]</c>), when declared.</summary>
    public int? Order { get; init; }

    /// <summary>The admin doesn't show the value (<c>[Hidden]</c>); every API still returns it.</summary>
    public bool Hidden { get; init; }
}

/// <summary>The items of a <c>list</c> field.</summary>
public sealed record ManifestItem
{
    public required string Kind { get; init; }
    public string? Format { get; init; }
    public string? Enum { get; init; }
}

public sealed record ManifestObject
{
    public required string Name { get; init; }
    public IReadOnlyList<ManifestField> Fields { get; init; } = [];
}

public sealed record ManifestRoute
{
    /// <summary>
    /// The pattern's steps: <c>parent</c>, <c>slug</c>, <c>literal:{segment}</c>, <c>field:{key}</c> (or
    /// <c>field:{key}:{format}</c> for a date), <c>ref:{field}:{targetField}</c> and <c>mount:{settingsType}:{field}</c>.
    /// </summary>
    public required IReadOnlyList<string> Tokens { get; init; }
    public bool Tree { get; init; }
}

public sealed record ManifestField
{
    public required string Key { get; init; }
    public required string Kind { get; init; }
    public string? Format { get; init; }
    public bool Required { get; init; }
    public bool Nullable { get; init; }
    public bool Localized { get; init; }

    /// <summary>
    /// The components field is a matched list (<c>[Matched]</c>): its items have the same keys and order in every language,
    /// each with its own texts (docs/spec/03-content-model.md#components). Absent when false.
    /// </summary>
    public bool Matched { get; init; }

    /// <summary>
    /// An item field is the same in every language of its matched list (<c>[Invariant]</c> on a field of an embedded
    /// component or a plain object in a list). It is its own member because <see cref="Localized"/> being false means
    /// something else on a standalone component's field. Absent when false.
    /// </summary>
    public bool MatchedInvariant { get; init; }

    /// <summary>
    /// Every target of the reference must have a variant in each language the entry is published in
    /// (<c>[RequiresTargetLanguage]</c> on a <c>Ref&lt;T&gt;</c> or <c>Refs&lt;T&gt;</c> field). Absent when false.
    /// </summary>
    public bool RequiresTargetLanguage { get; init; }

    public JsonNode? Default { get; init; }
    public ManifestConstraints? Constraints { get; init; }
    public bool BuiltIn { get; init; }

    /// <summary>The field's default label (<c>[Display(Name)]</c>), when declared; translations are in the manifest's labels.</summary>
    public string? Label { get; init; }

    /// <summary>The hint an empty field shows (<c>[Display(Placeholder)]</c>), when declared; translations are in the manifest's labels.</summary>
    public string? Placeholder { get; init; }

    /// <summary>The custom admin editor's key (<c>[Editor("extension/editor")]</c>), when declared. The admin uses its built-in editor when it doesn't have the extension's.</summary>
    public string? Editor { get; init; }

    /// <summary>The admin shows the field read-only (<c>[ReadOnly]</c>): it takes no edits, and preview hints leave it out.</summary>
    public bool ReadOnly { get; init; }

    /// <summary><c>ref</c>, <c>refs</c> and <c>asset</c>: the type keys a reference may point to.</summary>
    public IReadOnlyList<string>? Targets { get; init; }

    /// <summary><c>component</c> and <c>components</c>: the component type keys the field allows.</summary>
    public IReadOnlyList<string>? Components { get; init; }

    /// <summary><c>object</c>: the plain object type's name.</summary>
    public string? Object { get; init; }

    /// <summary>A reference or component field declared with an interface (<c>Ref&lt;IPage&gt;</c>): its name (<see cref="ManifestDocument.Interfaces"/>).</summary>
    public string? Interface { get; init; }

    /// <summary><c>enum</c>: the enum type's name.</summary>
    public string? Enum { get; init; }

    /// <summary><c>list</c>: the items' kind.</summary>
    public ManifestItem? Item { get; init; }

    /// <summary><c>richText</c>, when declared (<c>[RichText(Allow = …)]</c>): the nodes and marks the field allows.</summary>
    public ManifestRichTextAllow? Allow { get; init; }

    /// <summary>The permission editing the field needs (<c>[RequiresPermission&lt;T&gt;]</c>); recorded, enforced with authorization (M3).</summary>
    public string? RequiresPermission { get; init; }

    /// <summary>Earlier keys of the field (<c>[RenamedFrom]</c>): stored values are read through them, and they are served as deprecated aliases.</summary>
    public IReadOnlyList<string>? RenamedFrom { get; init; }

    /// <summary>A retired field (<c>[Retired]</c>): still served, read-only, until it is pruned.</summary>
    public bool Retired { get; init; }

    /// <summary>Queries may filter on it (<c>[Filterable]</c>): an expression index exists for it.</summary>
    public bool Filterable { get; init; }

    /// <summary>Queries may sort on it (<c>[Sortable]</c>): an expression index exists for it.</summary>
    public bool Sortable { get; init; }

    /// <summary>The full-text weight (<c>A</c>–<c>D</c>) when the field is part of the search document (<c>[Searchable]</c>): its text, or the published titles of the entries a reference leads to.</summary>
    public string? Searchable { get; init; }

    /// <summary>The field holds personal data (<c>[PersonalData]</c>): <c>sync pull --scrub</c> replaces its values (M10-B).</summary>
    public bool PersonalData { get; init; }

    /// <summary>What scrubbing puts in its place (<c>[PersonalData(Placeholder = …)]</c>, M10-B2): <c>{hash}</c> becomes 8 hex characters.</summary>
    public string? PersonalDataPlaceholder { get; init; }

    /// <summary>The admin doesn't show the field (<c>[Hidden]</c>); its values never carry stega marks.</summary>
    public bool Hidden { get; init; }

    /// <summary><c>false</c> when the field's values never carry stega marks (<c>[Stega(false)]</c>, docs/spec/07-frontend.md#stega).</summary>
    public bool? Stega { get; init; }

    /// <summary>
    /// Who reads the field on the Query API (<c>[Visibility]</c> on an entry type's own field, M20-B): <c>signedIn</c>,
    /// group keys (any of which admits a reader) or <c>nobody</c>. Absent for every reader.
    /// </summary>
    public IReadOnlyList<string>? Visibility { get; init; }
}

public sealed record ManifestConstraints
{
    public static ManifestConstraints None { get; } = new();

    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public int? MaxItems { get; init; }
    public string? Pattern { get; init; }
    public bool Unique { get; init; }
}

/// <summary>The rich-text nodes and marks a field allows.</summary>
public sealed record ManifestRichTextAllow
{
    public IReadOnlyList<string> Nodes { get; init; } = [];
    public IReadOnlyList<string> Marks { get; init; } = [];
}
