using System.Text.Json;

namespace Aronia.Cli.Manifest;

// The schema manifest as the CLI reads it (aronia.schema.json, format version 1; docs/spec/04-schema.md#manifest-format-version-1).
// The CLI is "protocol only": it has its own copy of the wire shape instead of a reference to Aronia.Core.
// Members it doesn't know are ignored, as the format requires of consumers.

internal sealed record SchemaManifest
{
    public int FormatVersion { get; init; }

    public string? Hash { get; init; }

    public List<ManifestSite> Sites { get; init; } = [];

    public List<ManifestType> Types { get; init; } = [];

    /// <summary>Plain object types (absent when the model has none).</summary>
    public List<ManifestObject>? Objects { get; init; }

    /// <summary>Enum types (absent when the model has none).</summary>
    public List<ManifestEnum>? Enums { get; init; }

    /// <summary>Named image presets (absent when the model declares none).</summary>
    public List<ManifestPreset>? Presets { get; init; }

    /// <summary>The interfaces reference and component fields are declared with (absent when there are none).</summary>
    public List<ManifestInterface>? Interfaces { get; init; }
}

/// <summary>An interface fields are declared with: its C# name, <c>entry</c> or <c>component</c>, the types implementing it and the fields they share.</summary>
internal sealed record ManifestInterface
{
    public string Name { get; init; } = "";

    public string Kind { get; init; } = "";

    public List<string> Types { get; init; } = [];

    public List<string> Fields { get; init; } = [];
}

internal sealed record ManifestPreset
{
    public string Name { get; init; } = "";

    public int? Width { get; init; }

    public int? Height { get; init; }

    public string? Fit { get; init; }

    /// <summary>The formats it renders in, the first by default (absent before M6: WebP and JPEG).</summary>
    public List<string>? Formats { get; init; }
}

internal sealed record ManifestEnum
{
    public string Name { get; init; } = "";

    public List<string> Values { get; init; } = [];

    /// <summary>Each current value and the earlier member names that name it.</summary>
    public Dictionary<string, List<string>>? RenamedFrom { get; init; }
}

/// <summary>A list field's items.</summary>
internal sealed record ManifestItem
{
    public string Kind { get; init; } = "";

    public string? Format { get; init; }

    public string? Enum { get; init; }
}

internal sealed record ManifestObject
{
    public string Name { get; init; } = "";

    public List<ManifestField> Fields { get; init; } = [];
}

internal sealed record ManifestSite
{
    public string Id { get; init; } = "";

    public List<string> Locales { get; init; } = [];

    public string? DefaultLocale { get; init; }

    public string? UrlStrategy { get; init; }
}

internal sealed record ManifestType
{
    public string Key { get; init; } = "";

    public string Name { get; init; } = "";

    /// <summary><c>page</c>, <c>entry</c>, <c>component</c> or <c>asset</c>.</summary>
    public string Kind { get; init; } = "";

    public bool Localized { get; init; }

    /// <summary>Component types: may also exist as a shared entry.</summary>
    public bool Standalone { get; init; }

    /// <summary>Asset types: <c>image</c>, <c>video</c>, <c>audio</c> or <c>file</c>.</summary>
    public string? AssetKind { get; init; }

    public string? TitleField { get; init; }

    /// <summary>A retired type: its entries are still served until it is pruned.</summary>
    public bool Retired { get; init; }

    /// <summary>One entry per site (settings, a footer); with <see cref="SingletonKey"/>, one per key (a menu).</summary>
    public bool Singleton { get; init; }

    public string? SingletonKey { get; init; }

    public List<ManifestField> Fields { get; init; } = [];

    /// <summary>Values computed when an entry is published (absent when the type has none).</summary>
    public List<ManifestField>? Computed { get; init; }

    /// <summary>A page type's route (null for other kinds).</summary>
    public ManifestRoute? Route { get; init; }

    public bool IsPage => Kind == "page";

    /// <summary>A page placed in a site's tree (its route pattern uses <c>.Parent()</c>).</summary>
    public bool IsTreePage => Route?.Tree == true;

    public bool IsComponent => Kind == "component";

    /// <summary>Whether entries of the type exist: every kind but a component type that isn't standalone.</summary>
    public bool IsEntryType => !IsComponent || Standalone;
}

/// <summary>A page type's route: here only whether it is a tree page.</summary>
internal sealed record ManifestRoute
{
    public bool Tree { get; init; }
}

internal sealed record ManifestField
{
    public string Key { get; init; } = "";

    public string Kind { get; init; } = "";

    /// <summary><c>[Filterable]</c>: listings take it in <c>where</c>.</summary>
    public bool Filterable { get; init; }

    /// <summary><c>[Sortable]</c>: listings take it in <c>sort</c>.</summary>
    public bool Sortable { get; init; }

    /// <summary><c>[PersonalData]</c>: <c>sync pull --scrub</c> replaces its values.</summary>
    public bool PersonalData { get; init; }

    /// <summary>What scrubbing puts in its place (<c>[PersonalData(Placeholder = …)]</c>).</summary>
    public string? PersonalDataPlaceholder { get; init; }

    /// <summary>
    /// <c>[Visibility]</c> on the field (M20-B): who reads it on the Query API (<c>signedIn</c>, group keys or
    /// <c>nobody</c>); other readers get the entry without it, so codegen makes it optional.
    /// </summary>
    public List<string>? Visibility { get; init; }

    /// <summary>For <c>number</c>: <c>int32</c>, <c>int64</c> or <c>float64</c>; for <c>text</c>, the <c>[Format]</c> hint (<c>email</c>, <c>url</c>, <c>color</c>).</summary>
    public string? Format { get; init; }

    /// <summary>The field's help text (<c>[Display(Description = …)]</c>), when declared.</summary>
    public string? Description { get; init; }

    public bool Required { get; init; }

    public bool Nullable { get; init; }

    public bool Localized { get; init; }

    /// <summary>The components field is a matched list (<c>[Matched]</c>).</summary>
    public bool Matched { get; init; }

    /// <summary>An item field is the same in every language of its matched list (<c>[Invariant]</c>).</summary>
    public bool MatchedInvariant { get; init; }

    public JsonElement? Default { get; init; }

    public ManifestConstraints? Constraints { get; init; }

    public bool BuiltIn { get; init; }

    /// <summary><c>ref</c>, <c>refs</c> and <c>asset</c>: the type keys a reference may point to.</summary>
    public List<string>? Targets { get; init; }

    /// <summary><c>component</c> and <c>components</c>: the component type keys allowed.</summary>
    public List<string>? Components { get; init; }

    /// <summary><c>object</c>: the plain object type's name.</summary>
    public string? Object { get; init; }

    /// <summary>A reference or component field declared with an interface: its name.</summary>
    public string? Interface { get; init; }

    /// <summary><c>enum</c>: the enum type's name.</summary>
    public string? Enum { get; init; }

    /// <summary><c>list</c>: the items' kind.</summary>
    public ManifestItem? Item { get; init; }

    /// <summary><c>richText</c>, when declared: the nodes and marks the field allows.</summary>
    public ManifestRichTextAllow? Allow { get; init; }

    /// <summary>Earlier keys of a renamed field (<c>[RenamedFrom]</c>): served as deprecated aliases.</summary>
    public List<string>? RenamedFrom { get; init; }

    /// <summary>A retired field: still served, read-only, until it is pruned.</summary>
    public bool Retired { get; init; }

    /// <summary>Set by codegen for a deprecated alias of a renamed field (not a manifest member): the current key.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AliasOf { get; init; }

    /// <summary>Set by codegen for a type's computed values (not a manifest member).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Computed { get; init; }
}

internal sealed record ManifestConstraints
{
    public int? MinLength { get; init; }

    public int? MaxLength { get; init; }

    public double? Min { get; init; }

    public double? Max { get; init; }

    public int? MaxItems { get; init; }

    public string? Pattern { get; init; }

    public bool Unique { get; init; }
}

internal sealed record ManifestRichTextAllow
{
    public List<string>? Nodes { get; init; }

    public List<string>? Marks { get; init; }
}
