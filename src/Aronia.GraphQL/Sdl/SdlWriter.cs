using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Aronia.Query;

namespace Aronia.GraphQL.Sdl;

/// <summary>
/// The GraphQL schema written from a manifest (docs/spec/06-api.md#graphql), with the names that tie it back to the
/// content model. The model's source generator writes it at build time (committed as <c>aronia.graphql</c> beside
/// <c>aronia.schema.json</c>) and the host writes it from the same manifest at startup: one writer, so the two can't drift.
/// </summary>
internal sealed class SdlSchema
{
    public string Sdl { get; set; } = "";

    /// <summary>Content type key → GraphQL object type name.</summary>
    public Dictionary<string, string> TypeNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Plain object type name → GraphQL object type name.</summary>
    public Dictionary<string, string> ObjectNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Enum name → GraphQL enum name.</summary>
    public Dictionary<string, string> EnumNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Interface (C# name) → GraphQL interface (entries) or union (components) name.</summary>
    public Dictionary<string, string> InterfaceNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Content type key → the GraphQL interfaces it implements besides <c>Entry</c>.</summary>
    public Dictionary<string, List<string>> Implements { get; } = new(StringComparer.Ordinal);

    /// <summary>Listing root field → content type key.</summary>
    public Dictionary<string, string> Listings { get; } = new(StringComparer.Ordinal);

    /// <summary>Counts root field → content type key, for the listable types with a field to count by.</summary>
    public Dictionary<string, string> Counts { get; } = new(StringComparer.Ordinal);

    /// <summary>Singleton root field → content type key.</summary>
    public Dictionary<string, string> Singletons { get; } = new(StringComparer.Ordinal);

    /// <summary><c>{owner}.{field}</c> (owner: a content type key or a plain object's name) → the union a component field returns.</summary>
    public Dictionary<string, string> Unions { get; } = new(StringComparer.Ordinal);

    /// <summary>What the schema couldn't name (a name used twice): the build fails with these (ARN0027).</summary>
    public List<SdlError> Errors { get; } = [];
}

/// <summary>
/// A name the schema couldn't give: the colliding <paramref name="Name"/>, why, and what took it second (the build
/// reports it there): <paramref name="OwnerKind"/> <c>type</c> (a content type's key), <c>field</c> (<c>{owner}.{key}</c>),
/// <c>enum</c>, <c>object</c> or <c>interface</c> (their C# names), <c>member</c> (an enum's C# name, a dot and the member's key), and <paramref name="Owner"/>.
/// </summary>
internal sealed class SdlError
{
    public SdlError(string name, string message, string ownerKind, string owner)
    {
        Name = name;
        Message = message;
        OwnerKind = ownerKind;
        Owner = owner;
    }

    public string Name { get; }

    public string Message { get; }

    public string OwnerKind { get; }

    public string Owner { get; }

    public override string ToString() => Message;
}

/// <summary>Writes <see cref="SdlSchema"/> from a manifest's JSON text.</summary>
internal static class SdlWriter
{
    /// <summary>The names the schema itself defines: content types, objects, enums and interfaces don't take them.</summary>
    public static readonly string[] BuiltInNames =
    [
        "Query", "Entry", "Sys", "Alternate", "RichText", "Link", "Breadcrumb", "Route", "EntryRoute", "Redirect", "Gone", "ResolveResult", "PageInfo",
        "ImagePresets", "JSON", "Date", "DateTime", "String", "Int", "Float", "Boolean", "ID", "StringFilter", "IntFilter", "FloatFilter",
        "BooleanFilter", "DateFilter", "DateTimeFilter", "IdFilter", "EntryIdFilter", "IdsFilter", "StringsFilter", "TreeConnection", "TreeItem", "EntryConnection", "SearchConnection",
        "EntryWhere", "EntrySort", "EntryType", "SearchHit", "SearchSnippet", "SnippetMatch", "SnippetSection", "SearchTotalKind",
    ];

    /// <summary>The root fields that aren't per type.</summary>
    public static readonly string[] FixedRootFields = ["resolve", "entry", "entries", "tree", "search"];

    /// <summary>
    /// The names of the types every count returns, written only for a model with a field to count by. They are claimed after
    /// the model's own, so a model type that already has one of them fails the build instead of taking a new name.
    /// </summary>
    public const string ValueCounts = "ValueCounts", ValueCount = "ValueCount", CountedValue = "CountedValue", CountedEntry = "CountedEntry",
        CountedString = "CountedString", CountedNumber = "CountedNumber", CountedBoolean = "CountedBoolean";

    private static readonly string[] CountNames = [ValueCounts, ValueCount, CountedValue, CountedEntry, CountedString, CountedNumber, CountedBoolean];

    private const string SystemSortKeys = "publishedAt,updatedAt,createdAt,firstPublishedAt,title";

    public static SdlSchema Write(string manifestJson)
    {
        var root = ManifestJson.Parse(manifestJson) as Dictionary<string, object?> ?? throw new FormatException("The manifest isn't a JSON object.");
        return new Writer(root).Run();
    }

    private sealed class Writer(Dictionary<string, object?> manifest)
    {
        private readonly SdlSchema _result = new();
        private readonly Dictionary<string, string> _claimed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Kind, string Owner)> _owners = new(StringComparer.Ordinal);
        private readonly List<Dictionary<string, object?>> _types = manifest.Objects("types").OrderBy(t => t.Str("key"), StringComparer.Ordinal).ToList();
        private readonly List<Dictionary<string, object?>> _objects = manifest.Objects("objects");
        private readonly List<Dictionary<string, object?>> _enums = manifest.Objects("enums");
        private readonly List<Dictionary<string, object?>> _interfaces = manifest.Objects("interfaces");
        private readonly List<string> _presets = manifest.Objects("presets").Select(p => p.Str("name")).OfType<string>().ToList();
        private readonly SortedDictionary<string, string> _unionDefinitions = new(StringComparer.Ordinal);

        private static bool IsEntryType(Dictionary<string, object?> type) => type.Str("kind") is "page" or "entry" or "asset";

        private static bool IsListable(Dictionary<string, object?> type) => IsEntryType(type) && !type.Bool("singleton");

        /// <summary>The fields a listable type's entries are counted by: exactly those the query engine takes.</summary>
        private static List<string> CountKeys(Dictionary<string, object?> type) => !IsListable(type) ? []
            : type.Objects("fields").Where(f => CountableFields.Contains(f.Bool("filterable"), f.Str("kind"), f.Obj("item")?.Str("kind"))).Select(f => f.Str("key")!).ToList();

        private void Claim(string name, string what, string ownerKind, string owner)
        {
            if (_claimed.TryGetValue(name, out var other))
            {
                _result.Errors.Add(new SdlError(name, $"the GraphQL name '{name}' would name both {other} and {what}: rename one of them", ownerKind, owner));
                return;
            }
            _claimed[name] = what;
            _owners[name] = (ownerKind, owner);
        }

        private string Free(string preferred, string fallback) => _claimed.ContainsKey(preferred) ? fallback : preferred;

        public SdlSchema Run()
        {
            foreach (var name in BuiltInNames)
            {
                _claimed[name] = "a type the schema defines";
            }
            // Names, in a fixed order: content types (by key), enums, plain objects, interfaces, then the names derived
            // from them. A content type, enum or object whose name the schema already uses takes a suffix; a derived name
            // that is taken fails the build.
            foreach (var type in _types)
            {
                var key = type.Str("key")!;
                var name = Pascal(key);
                var entry = IsEntryType(type);
                name = Free(name, name + (entry ? "Entry" : "Component"));
                Claim(name, $"the content type '{key}'", "type", key);
                _result.TypeNames[key] = name;
                // These are the values of the EntryType enum.
                if (entry && key is "true" or "false" or "null")
                {
                    _result.Errors.Add(new SdlError(key,
                        $"the content type '{key}' is keyed '{key}', and no value of a GraphQL enum is called that: give it another key, with [RenamedFrom(\"{key}\")] on the class if content holds it",
                        "type", key));
                }
            }
            foreach (var e in _enums.OrderBy(e => e.Str("name"), StringComparer.Ordinal))
            {
                var name = e.Str("name")!;
                var graph = Free(name, name + "Enum");
                Claim(graph, $"the enum '{name}'", "enum", name);
                _result.EnumNames[name] = graph;
            }
            foreach (var e in _enums.OrderBy(e => e.Str("name"), StringComparer.Ordinal))
            {
                foreach (var value in e.Strings("values").Where(v => v is "true" or "false" or "null"))
                {
                    var name = e.Str("name")!;
                    _result.Errors.Add(new SdlError(value,
                        $"a member of the enum '{name}' is stored as '{value}', and no value of a GraphQL enum is called that: rename the member (or give it another key with [EnumKey]), with [RenamedFrom(\"{value}\")] if content holds it",
                        "member", name + "." + value));
                }
            }
            foreach (var obj in _objects.OrderBy(o => o.Str("name"), StringComparer.Ordinal))
            {
                var name = obj.Str("name")!;
                var graph = Free(name, name + "Object");
                Claim(graph, $"the plain object type '{name}'", "object", name);
                _result.ObjectNames[name] = graph;
            }
            foreach (var i in _interfaces.OrderBy(i => i.Str("name"), StringComparer.Ordinal))
            {
                var name = i.Str("name")!;
                var stripped = name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]) ? name.Substring(1) : name;
                var graph = Free(stripped, name);
                Claim(graph, $"the interface '{name}'", "interface", name);
                _result.InterfaceNames[name] = graph;
                if (i.Str("kind") == "entry")
                {
                    foreach (var key in i.Strings("types"))
                    {
                        if (!_result.Implements.TryGetValue(key, out var list))
                        {
                            _result.Implements[key] = list = [];
                        }
                        list.Add(graph);
                    }
                }
            }
            foreach (var e in _enums)
            {
                Claim(_result.EnumNames[e.Str("name")!] + "Filter", $"the filter input of the enum '{e.Str("name")}'", "enum", e.Str("name")!);
            }
            foreach (var type in _types.Where(IsListable))
            {
                var name = _result.TypeNames[type.Str("key")!];
                Claim(name + "Where", $"the where input of '{type.Str("key")}'", "type", type.Str("key")!);
                Claim(name + "Sort", $"the sort enum of '{type.Str("key")}'", "type", type.Str("key")!);
                Claim(name + "Connection", $"the connection of '{type.Str("key")}'", "type", type.Str("key")!);
            }
            var counted = _types.Where(t => CountKeys(t).Count > 0).ToList();
            foreach (var type in counted)
            {
                var key = type.Str("key")!;
                Claim(_result.TypeNames[key] + "CountBy", $"the fields '{key}' is counted by", "type", key);
                foreach (var field in CountKeys(type).Where(k => k is "true" or "false" or "null"))
                {
                    _result.Errors.Add(new SdlError(field, $"'{key}' can be counted by the field '{field}', and no value of a GraphQL enum is called that: rename the field", "field", key + "." + field));
                }
            }
            if (counted.Count > 0)
            {
                foreach (var name in CountNames)
                {
                    if (_claimed.TryGetValue(name, out var other))
                    {
                        // Reported on the model's type: the schema's can't be renamed.
                        var (kind, owner) = _owners[name];
                        _result.Errors.Add(new SdlError(name, $"the GraphQL name '{name}' would name both {other} and a type the schema's counts return: rename the first", kind, owner));
                        continue;
                    }
                    _claimed[name] = "a type the schema's counts return";
                }
            }
            // Root fields: the fixed ones, a listing per listable type, a field per singleton type, and the counts of each
            // type that has a field to count by.
            var roots = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in FixedRootFields)
            {
                roots[field] = "a root field the schema defines";
            }
            foreach (var type in _types.Where(IsEntryType))
            {
                var key = type.Str("key")!;
                var field = type.Bool("singleton") ? Camel(key) : type.Str("plural") ?? Plural(Camel(key));
                if (roots.TryGetValue(field, out var other))
                {
                    _result.Errors.Add(new SdlError(field, $"the GraphQL root field '{field}' would be both {other} and the {(type.Bool("singleton") ? "singleton" : "listing")} of '{key}': rename the type", "type", key));
                    continue;
                }
                roots[field] = $"the {(type.Bool("singleton") ? "singleton" : "listing")} of '{key}'";
                (type.Bool("singleton") ? _result.Singletons : _result.Listings)[field] = key;
            }
            foreach (var type in counted)
            {
                var key = type.Str("key")!;
                var field = Camel(key) + "Counts";
                if (roots.TryGetValue(field, out var other))
                {
                    _result.Errors.Add(new SdlError(field, $"the GraphQL root field '{field}' would be both {other} and the counts of '{key}': rename one of the types", "type", key));
                    continue;
                }
                roots[field] = $"the counts of '{key}'";
                _result.Counts[field] = key;
            }

            var sdl = new StringBuilder();
            sdl.Append("# The read-only GraphQL schema of the Query API (docs/spec/06-api.md#graphql), written from the content model's\n");
            sdl.Append("# manifest (").Append(manifest.Str("hash") ?? "?").Append("). The model build writes it; don't edit it by hand.\n\n");
            sdl.Append("schema {\n  query: Query\n}\n\n");
            sdl.Append(Fixed);
            sdl.Append('\n');
            if (_presets.Count > 0)
            {
                sdl.Append("\"An image's URL in each image preset asked for.\"\ntype ImagePresets {\n");
                foreach (var preset in _presets)
                {
                    sdl.Append("  ").Append(preset).Append(": String\n");
                }
                sdl.Append("}\n\n");
            }
            Interfaces(sdl);
            Enums(sdl);
            var body = new StringBuilder();
            Objects(body);
            Types(body);
            foreach (var union in _unionDefinitions)
            {
                sdl.Append(union.Value).Append("\n\n");
            }
            sdl.Append(body);
            Query(sdl);
            _result.Sdl = sdl.ToString();
            return _result;
        }

        private void Interfaces(StringBuilder sdl)
        {
            foreach (var i in _interfaces.OrderBy(i => i.Str("name"), StringComparer.Ordinal))
            {
                var name = _result.InterfaceNames[i.Str("name")!];
                var members = i.Strings("types").Where(_result.TypeNames.ContainsKey).Select(k => _result.TypeNames[k]).ToList();
                if (i.Str("kind") == "component")
                {
                    if (members.Count > 0)
                    {
                        sdl.Append(Describe($"Components of the interface {i.Str("name")}.")).Append("union ").Append(name).Append(" = ").Append(string.Join(" | ", members)).Append("\n\n");
                    }
                    continue;
                }
                var implementers = i.Strings("types").Select(k => _types.FirstOrDefault(t => t.Str("key") == k)).OfType<Dictionary<string, object?>>().ToList();
                sdl.Append(Describe($"Entries of the interface {i.Str("name")}: {string.Join(", ", members)}.")).Append("interface ").Append(name).Append(" implements Entry {\n  id: ID!\n  locale: String\n  sys: Sys!\n");
                if (implementers.Count > 0 && implementers.All(t => t.Str("kind") == "asset"))
                {
                    AssetFields(sdl);
                }
                foreach (var key in i.Strings("fields"))
                {
                    // A shared field whose GraphQL type is the same in every implementer (a component union named per type isn't).
                    var rendered = implementers.Select(t => t.Objects("fields").FirstOrDefault(f => f.Str("key") == key) is { } f ? OutputType(t.Str("key")!, f) : null).Distinct().ToList();
                    if (rendered.Count == 1 && rendered[0] is { } output && key is not ("id" or "locale" or "sys"))
                    {
                        sdl.Append("  ").Append(key).Append(": ").Append(output).Append('\n');
                    }
                }
                sdl.Append("}\n\n");
            }
        }

        private void Enums(StringBuilder sdl)
        {
            foreach (var e in _enums.OrderBy(e => e.Str("name"), StringComparer.Ordinal))
            {
                var name = _result.EnumNames[e.Str("name")!];
                sdl.Append("enum ").Append(name).Append(" {\n");
                foreach (var value in e.Strings("values"))
                {
                    sdl.Append("  ").Append(value).Append('\n');
                }
                sdl.Append("}\n\n");
                sdl.Append("input ").Append(name).Append("Filter {\n  eq: ").Append(name).Append("\n  ne: ").Append(name).Append("\n  in: [").Append(name)
                    .Append("!]\n  nin: [").Append(name).Append("!]\n  exists: Boolean\n}\n\n");
            }
        }

        private void Objects(StringBuilder sdl)
        {
            foreach (var obj in _objects.OrderBy(o => o.Str("name"), StringComparer.Ordinal))
            {
                var name = obj.Str("name")!;
                sdl.Append(Describe($"The plain object {name}.")).Append("type ").Append(_result.ObjectNames[name]).Append(" {\n  \"In a list of objects: the item's key.\"\n  key: String\n");
                Fields(sdl, name, obj.Objects("fields"), ["key"]);
                sdl.Append("}\n\n");
            }
        }

        private void Types(StringBuilder sdl)
        {
            foreach (var type in _types)
            {
                var key = type.Str("key")!;
                var name = _result.TypeNames[key];
                var kind = type.Str("kind")!;
                var asset = kind == "asset";
                var display = type.Str("name") ?? key;
                var reserved = new List<string>();
                if (kind == "component")
                {
                    sdl.Append(Describe($"{display}: the component type '{key}'.")).Append("type ").Append(name).Append(" {\n  key: String\n");
                    reserved.Add("key");
                }
                else
                {
                    var interfaces = _result.Implements.TryGetValue(key, out var list) ? list : [];
                    sdl.Append(Describe($"{display}: the {kind} type '{key}'{(type.Bool("singleton") ? " (a singleton)" : "")}{(type.Bool("retired") ? " (retired)" : "")}."))
                        .Append("type ").Append(name).Append(" implements ").Append(string.Join(" & ", new[] { "Entry" }.Concat(interfaces)))
                        .Append(" {\n  id: ID!\n  locale: String\n  sys: Sys!\n");
                    reserved.AddRange(["id", "locale", "sys"]);
                    if (asset)
                    {
                        AssetFields(sdl);
                        reserved.AddRange(["url", "mediaType", "width", "height", "duration", "createdAt", "focalPoint", "presets"]);
                    }
                }
                Fields(sdl, key, type.Objects("fields").Where(f => !(asset && f.Str("kind") == "blob")).Concat(type.Objects("computed")), reserved);
                sdl.Append("}\n\n");
                if (IsListable(type))
                {
                    Listing(sdl, type, name);
                }
            }
        }

        private void AssetFields(StringBuilder sdl)
        {
            sdl.Append("  \"The file's URL.\"\n  url: String\n  mediaType: String\n  width: Int\n  height: Int\n  \"Seconds, for video and audio when the host could read it.\"\n  duration: Float\n  \"When the file was uploaded.\"\n  createdAt: DateTime\n  focalPoint: JSON\n");
            if (_presets.Count > 0)
            {
                sdl.Append("  \"The image presets' URLs, by preset (each one asked for is returned).\"\n  presets: ImagePresets\n");
            }
        }

        private void Fields(StringBuilder sdl, string owner, IEnumerable<Dictionary<string, object?>> fields, List<string> reserved)
        {
            var list = fields.ToList();
            var keys = new HashSet<string>(list.Select(f => f.Str("key")!), StringComparer.Ordinal);
            foreach (var field in list)
            {
                var key = field.Str("key")!;
                if (reserved.Contains(key))
                {
                    _result.Errors.Add(new SdlError(key, $"the field '{owner}.{key}' has a key the GraphQL type uses itself ({string.Join(", ", reserved)}): rename it", "field", owner + "." + key));
                    continue;
                }
                var output = OutputType(owner, field);
                if (field.Strings("visibility").Count > 0 && output.EndsWith("!", StringComparison.Ordinal))
                {
                    // A field with a visibility is left out for readers it doesn't admit, so it is nullable (M20-B).
                    output = output.Substring(0, output.Length - 1);
                }
                if (field.Bool("retired"))
                {
                    sdl.Append("  ").Append(key).Append(": ").Append(output).Append(" @deprecated(reason: \"Retired: it will be pruned.\")\n");
                }
                else
                {
                    sdl.Append("  ").Append(key).Append(": ").Append(output).Append('\n');
                }
                // A renamed field's earlier keys are served beside it while [RenamedFrom] stays, as deprecated aliases.
                foreach (var earlier in field.Strings("renamedFrom").Where(k => !keys.Contains(k) && !reserved.Contains(k)))
                {
                    keys.Add(earlier);
                    sdl.Append("  ").Append(earlier).Append(": ").Append(output).Append(" @deprecated(reason: \"Renamed to '").Append(key).Append("'.\")\n");
                }
            }
        }

        private string OutputType(string owner, Dictionary<string, object?> field)
        {
            var kind = field.Str("kind");
            switch (kind)
            {
                case "text" or "slug" or "time" or "decimal":
                    return "String";
                case "number":
                    return field.Str("format") is "int32" ? "Int" : "Float";
                case "boolean":
                    return "Boolean";
                case "date":
                    return "Date";
                case "instant":
                    return "DateTime";
                case "richText":
                    return "RichText";
                case "enum":
                    return field.Str("enum") is { } e && _result.EnumNames.TryGetValue(e, out var enumName) ? enumName : "String";
                case "link":
                    return "Link";
                case "ref" or "asset":
                    return RefType(field);
                case "refs":
                    return "[" + RefType(field) + "!]!";
                case "component":
                    return ComponentType(owner, field);
                case "components":
                    return "[" + ComponentType(owner, field) + "!]!";
                case "object":
                    return field.Str("object") is { } o && _result.ObjectNames.TryGetValue(o, out var objectName) ? objectName : "JSON";
                case "objects":
                    return field.Str("object") is { } os && _result.ObjectNames.TryGetValue(os, out var objectsName) ? "[" + objectsName + "!]!" : "JSON";
                case "list":
                    return "[" + (field.Obj("item") is { } item ? OutputType(owner, item) : "String") + "]";
                default:
                    return "JSON";
            }
        }

        private string RefType(Dictionary<string, object?> field)
        {
            if (field.Str("interface") is { } declared && _result.InterfaceNames.TryGetValue(declared, out var name))
            {
                return name;
            }
            var targets = field.Strings("targets");
            return targets.Count == 1 && _result.TypeNames.TryGetValue(targets[0], out var only) ? only : "Entry";
        }

        private string ComponentType(string owner, Dictionary<string, object?> field)
        {
            if (field.Str("interface") is { } declared && _result.InterfaceNames.TryGetValue(declared, out var name))
            {
                return name;
            }
            var components = field.Strings("components").Where(_result.TypeNames.ContainsKey).ToList();
            if (components.Count == 0)
            {
                return "JSON";
            }
            if (components.Count == 1)
            {
                return _result.TypeNames[components[0]];
            }
            var unionKey = owner + "." + field.Str("key");
            if (_result.Unions.TryGetValue(unionKey, out var existing))
            {
                return existing;
            }
            var ownerName = _result.TypeNames.TryGetValue(owner, out var typeName) ? typeName : _result.ObjectNames.TryGetValue(owner, out var objectName) ? objectName : Pascal(owner);
            var union = ownerName + Pascal(field.Str("key")!);
            Claim(union, $"the union of '{owner}.{field.Str("key")}'", "field", owner + "." + field.Str("key"));
            _result.Unions[unionKey] = union;
            _unionDefinitions[union] = $"{Describe($"The components '{owner}.{field.Str("key")}' allows.")}union {union} = {string.Join(" | ", components.Select(c => _result.TypeNames[c]))}";
            return union;
        }

        private void Listing(StringBuilder sdl, Dictionary<string, object?> type, string name)
        {
            sdl.Append("input ").Append(name).Append("Where {\n  and: [").Append(name).Append("Where!]\n  or: [").Append(name).Append("Where!]\n  not: ").Append(name).Append("Where\n");
            var fields = type.Objects("fields");
            foreach (var f in fields.Where(f => f.Bool("filterable")))
            {
                if (FilterType(f) is { } filter)
                {
                    sdl.Append("  ").Append(f.Str("key")).Append(": ").Append(filter).Append('\n');
                }
            }
            sdl.Append(SystemWhereFields).Append("}\n\n");
            sdl.Append("enum ").Append(name).Append("Sort {\n");
            foreach (var key in fields.Where(f => f.Bool("sortable")).Select(f => f.Str("key")!).Concat(SystemSortKeys.Split(',')).Distinct())
            {
                sdl.Append("  ").Append(key).Append("_ASC\n  ").Append(key).Append("_DESC\n");
            }
            sdl.Append("}\n\n");
            sdl.Append(Describe($"A page of '{type.Str("key")}' entries.")).Append("type ").Append(name).Append("Connection {\n  nodes: [").Append(name)
                .Append("!]!\n  pageInfo: PageInfo!\n  \"With it selected, the listing counts every match.\"\n  totalCount: Int\n}\n\n");
            var counts = CountKeys(type);
            if (counts.Count > 0)
            {
                sdl.Append(Describe($"The fields '{type.Str("key")}' entries are counted by.")).Append("enum ").Append(name).Append("CountBy {\n");
                foreach (var key in counts)
                {
                    sdl.Append("  ").Append(key).Append('\n');
                }
                sdl.Append("}\n\n");
            }
        }

        private const string SystemWhereFields = "  id: EntryIdFilter\n  publishedAt: DateTimeFilter\n  updatedAt: DateTimeFilter\n  createdAt: DateTimeFilter\n  firstPublishedAt: DateTimeFilter\n  locale: StringFilter\n  parent: IdFilter\n  ancestor: IdFilter\n";

        private string? FilterType(Dictionary<string, object?> field) => field.Str("kind") switch
        {
            "text" or "slug" or "time" => "StringFilter",
            "number" => field.Str("format") is "int32" ? "IntFilter" : "FloatFilter",
            "boolean" => "BooleanFilter",
            "date" => "DateFilter",
            "instant" => "DateTimeFilter",
            "enum" when field.Str("enum") is { } e && _result.EnumNames.TryGetValue(e, out var name) => name + "Filter",
            "ref" or "asset" => "IdFilter",
            "refs" => "IdsFilter",
            "list" => "StringsFilter",
            _ => null,
        };

        private void Query(StringBuilder sdl)
        {
            var entryTypes = _types.Where(IsEntryType).Select(t => t.Str("key")!).ToList();
            if (entryTypes.Count > 0)
            {
                sdl.Append("\"The entry types, as entries and search take them.\"\nenum EntryType {\n");
                foreach (var key in entryTypes)
                {
                    sdl.Append("  ").Append(key).Append('\n');
                }
                sdl.Append("}\n\n");
                sdl.Append("\"What a listing of several types filters on: the fields every entry has.\"\ninput EntryWhere {\n  and: [EntryWhere!]\n  or: [EntryWhere!]\n  not: EntryWhere\n")
                    .Append(SystemWhereFields).Append("}\n\n");
                sdl.Append("enum EntrySort {\n");
                foreach (var key in SystemSortKeys.Split(','))
                {
                    sdl.Append("  ").Append(key).Append("_ASC\n  ").Append(key).Append("_DESC\n");
                }
                sdl.Append("}\n\n");
                sdl.Append("\"A page of entries of several types.\"\ntype EntryConnection {\n  nodes: [Entry!]!\n  pageInfo: PageInfo!\n  \"With it selected, the listing counts every match.\"\n  totalCount: Int\n}\n\n");
                sdl.Append("\"A page of search results, best first.\"\ntype SearchConnection {\n  nodes: [Entry!]!\n  \"The same results with what matched in each.\"\n  hits: [SearchHit!]!\n  pageInfo: PageInfo!\n  \"With it selected, the search counts its hits.\"\n  totalCount: Int\n  \"With it selected, the search counts its hits too; what the count means.\"\n  totalKind: SearchTotalKind\n}\n\n");
                sdl.Append("\"How a search's total counts: every match, the full-text ranked cap with more matches beyond it, or the documents semantic and hybrid search ranked.\"\nenum SearchTotalKind {\n  EXACT\n  MORE_THAN\n  RANKED\n}\n\n");
                sdl.Append("\"A search result and what matched in it.\"\ntype SearchHit {\n  node: Entry!\n  \"An excerpt of the entry's searchable text with the matches marked (null when it has none). Selecting it makes the search excerpt each result.\"\n  snippet: SearchSnippet\n}\n\n");
                sdl.Append("\"An excerpt of an entry's searchable text.\"\ntype SearchSnippet {\n  text: String!\n  \"Where the matches are in text, as UTF-16 offsets.\"\n  matches: [SnippetMatch!]!\n  \"The heading above the first match, when it is in a rich text field below a heading.\"\n  section: SnippetSection\n}\n\n");
                sdl.Append("\"A match in a snippet: text from start up to end.\"\ntype SnippetMatch {\n  start: Int!\n  end: Int!\n}\n\n");
                sdl.Append("\"Where a snippet's first match is: under a heading of a rich text field.\"\ntype SnippetSection {\n  \"The rich text field's key.\"\n  field: String!\n  \"The heading's position among the field's top-level headings, 0 first.\"\n  index: Int!\n  heading: String!\n  level: Int!\n  \"The heading's own anchor (attrs.id), when it names one.\"\n  id: String\n}\n\n");
                sdl.Append("\"How search finds and ranks: full text (the default), by meaning (vector search), or both fused by reciprocal rank.\"\nenum SearchMode {\n  FTS\n  SEMANTIC\n  HYBRID\n}\n\n");
            }
            if (_result.Counts.Count > 0)
            {
                sdl.Append(Counted);
                sdl.Append('\n');
            }
            sdl.Append("type Query {\n");
            sdl.Append("  \"The catch-all route: the entry published at a path (in locale, required with a host per locale), a redirect, or gone for good (410).\"\n  resolve(site: String, path: String!, locale: String): ResolveResult\n");
            sdl.Append("  \"One entry, in a locale of the site (or the first locale of its chain where it is live).\"\n  entry(id: ID!, site: String, locale: String): Entry\n");
            if (entryTypes.Count > 0)
            {
                sdl.Append("  \"Entries of several types (or of any type), filtered and sorted on the fields every entry has, paged.\"\n");
                sdl.Append("  entries(site: String, locale: String, types: [EntryType!], where: EntryWhere, sort: [EntrySort!], first: Int, after: String, offset: Int): EntryConnection\n");
                sdl.Append("  \"Search over the [Searchable] fields, best first: full text, or with vector search by meaning or both (mode), filtered on the fields every entry has (across types: the system fields).\"\n");
                sdl.Append("  search(site: String, locale: String, q: String!, types: [EntryType!], where: EntryWhere, mode: SearchMode, prefix: Boolean, first: Int, after: String, offset: Int): SearchConnection\n");
            }
            sdl.Append("  \"A page of a navigation tree: a page and its descendants (depth levels below it, every level by default, at most 64) in depth-first pre-order, paged.\"\n  tree(site: String, root: ID, depth: Int, locale: String, first: Int, after: String): TreeConnection\n");
            foreach (var type in _types.Where(IsEntryType))
            {
                var key = type.Str("key")!;
                var name = _result.TypeNames[key];
                if (type.Bool("singleton"))
                {
                    if (_result.Singletons.ContainsValue(key))
                    {
                        var field = _result.Singletons.First(s => s.Value == key).Key;
                        sdl.Append("  \"The site's '").Append(key).Append("'.\"\n  ").Append(field).Append("(site: String, ").Append(type.Str("singletonKey") is null ? "" : "key: String!, ")
                            .Append("locale: String): ").Append(name).Append('\n');
                    }
                    continue;
                }
                if (_result.Listings.ContainsValue(key))
                {
                    var field = _result.Listings.First(s => s.Value == key).Key;
                    sdl.Append("  \"A listing of '").Append(key).Append("' entries, filtered, sorted and paged.\"\n  ").Append(field)
                        .Append("(site: String, locale: String, where: ").Append(name).Append("Where, sort: [").Append(name)
                        .Append("Sort!], first: Int, after: String, offset: Int): ").Append(name).Append("Connection\n");
                }
                if (_result.Counts.ContainsValue(key))
                {
                    var field = _result.Counts.First(s => s.Value == key).Key;
                    sdl.Append("  \"How many of the '").Append(key).Append("' entries a listing with the same where has for each value of a field, the largest counts first.\"\n  ").Append(field)
                        .Append("(site: String, locale: String, by: ").Append(name).Append("CountBy!, where: ").Append(name).Append("Where, first: Int): ").Append(ValueCounts).Append('\n');
                }
            }
            sdl.Append("}\n");
        }

        private static string Describe(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n";
    }

    public static string Pascal(string key) => key.Length == 0 ? key : char.ToUpperInvariant(key[0]) + key.Substring(1);

    public static string Camel(string key) => key.Length == 0 ? key : char.ToLowerInvariant(key[0]) + key.Substring(1);

    public static string Plural(string word)
    {
        if (word.Length > 1 && word[word.Length - 1] == 'y' && "aeiou".IndexOf(word[word.Length - 2]) < 0)
        {
            return word.Substring(0, word.Length - 1) + "ies";
        }
        return word.EndsWith("s", StringComparison.Ordinal) || word.EndsWith("x", StringComparison.Ordinal) || word.EndsWith("ch", StringComparison.Ordinal)
            || word.EndsWith("sh", StringComparison.Ordinal) ? word + "es" : word + "s";
    }

    /// <summary>What a count returns, the same for every type (a value's kind follows the field counted by).</summary>
    private const string Counted = """
        "How many entries have each value of a field."
        type ValueCounts {
          "The largest counts first."
          items: [ValueCount!]!
          "Whether there are more values than first asked for. There are no pages."
          more: Boolean!
        }

        "A value of the field, and how many entries have it."
        type ValueCount {
          count: Int!
          value: CountedValue!
        }

        "A field's value: an entry for a reference, a string (an enum's is its key), a number or a boolean."
        union CountedValue = CountedEntry | CountedString | CountedNumber | CountedBoolean

        "The entry a reference points to, with what a reference carries of it and no more."
        type CountedEntry {
          id: ID!
          "Its content type's key."
          type: String!
          title: String
          url: String
        }

        type CountedString {
          string: String!
        }

        type CountedNumber {
          number: Float!
        }

        type CountedBoolean {
          boolean: Boolean!
        }

        """;

    /// <summary>The definitions every schema has: scalars, directives, <c>Entry</c>, <c>Sys</c>, routes and redirects, filters.</summary>
    private const string Fixed = """
        "Skips this field or fragment when the argument is true."
        directive @skip(if: Boolean!) on FIELD | FRAGMENT_SPREAD | INLINE_FRAGMENT

        "Includes this field or fragment only when the argument is true."
        directive @include(if: Boolean!) on FIELD | FRAGMENT_SPREAD | INLINE_FRAGMENT

        "Marks a field the schema still serves but that will go: a renamed field's earlier key, or a retired field."
        directive @deprecated(reason: String = "No longer supported") on FIELD_DEFINITION | ENUM_VALUE

        "Any JSON value: rich text documents, geo points, JSON fields."
        scalar JSON

        "A calendar date, yyyy-MM-dd."
        scalar Date

        "An instant, ISO 8601 in UTC."
        scalar DateTime

        "An entry of any type."
        interface Entry {
          id: ID!
          locale: String
          sys: Sys!
        }

        "What every entry carries besides its fields."
        type Sys {
          title: String
          url: String
          "The locale url is a URL of (with a host per locale, the origin to put it on): a reference's may be the locale read in, served from a fallback's content."
          locale: String
          site: String
          status: String
          version: ID
          parent: ID
          createdAt: DateTime
          updatedAt: DateTime
          publishedAt: DateTime
          firstPublishedAt: DateTime
          requestedLocale: String
          alternates: [Alternate!]!
        }

        "The same entry's URL in another locale."
        type Alternate {
          locale: String!
          url: String
        }

        "A rich-text document (the portable AST, docs/spec/07-frontend.md#rich-text)."
        type RichText {
          json: JSON
        }

        "A link: to an entry (ref, its URL in url), or to an external URL."
        type Link {
          kind: String
          url: String
          "The locale an internal link's url is a URL of (with a host per locale, the origin to put it on)."
          locale: String
          href: String
          anchor: String
          query: String
          ref: Entry
        }

        "An ancestor of a resolved page."
        type Breadcrumb {
          id: ID!
          title: String
          url: String
          "The locale url is a URL of (with a host per locale, the origin to put it on)."
          locale: String
        }

        "The route a path resolved to."
        type Route {
          site: String!
          locale: String!
          path: String!
          canonical: String
          "The locale canonical is a URL of (with a host per locale, the origin to put it on)."
          canonicalLocale: String
        }

        "A path that resolved to a published entry."
        type EntryRoute {
          entry: Entry!
          route: Route!
          breadcrumbs: [Breadcrumb!]!
        }

        "A path that redirects: the front end answers with the status and location."
        type Redirect {
          location: String!
          status: Int!
          "When location is a path of the site: the locale it is a URL of (with a host per locale, the origin to put it on)."
          locale: String
        }

        "A path that is gone for good (410): the front end answers with its not-found page and status 410."
        type Gone {
          "The locale of the path."
          locale: String!
        }

        "What resolve returns: an entry, a redirect, or gone for good (410)."
        union ResolveResult = EntryRoute | Redirect | Gone

        "Where the next page starts (endCursor, given to after) and whether there is one."
        type PageInfo {
          endCursor: String
          hasNextPage: Boolean!
        }

        "A page of a navigation tree: pages in depth-first pre-order (siblings by sort order), each after its parent. Page with after until hasNextPage is false; a page can hold fewer nodes than asked for."
        type TreeConnection {
          nodes: [TreeItem!]!
          pageInfo: PageInfo!
          "Changes whenever the locale's tree may have changed: a change between pages means pages may have been skipped or repeated, so start again."
          treeVersion: String!
        }

        "A page in a tree: its entry (its parent in sys.parent), how many levels below the root it is, and whether it has children live in the locale."
        type TreeItem {
          entry: Entry!
          depth: Int!
          hasChildren: Boolean!
        }

        input StringFilter {
          eq: String
          ne: String
          in: [String!]
          nin: [String!]
          gt: String
          gte: String
          lt: String
          lte: String
          exists: Boolean
          startsWith: String
          containsText: String
          match: String
        }

        input IntFilter {
          eq: Int
          ne: Int
          in: [Int!]
          nin: [Int!]
          gt: Int
          gte: Int
          lt: Int
          lte: Int
          exists: Boolean
        }

        input FloatFilter {
          eq: Float
          ne: Float
          in: [Float!]
          nin: [Float!]
          gt: Float
          gte: Float
          lt: Float
          lte: Float
          exists: Boolean
        }

        input BooleanFilter {
          eq: Boolean
          ne: Boolean
          exists: Boolean
        }

        input DateFilter {
          eq: Date
          ne: Date
          in: [Date!]
          nin: [Date!]
          gt: Date
          gte: Date
          lt: Date
          lte: Date
          exists: Boolean
        }

        input DateTimeFilter {
          eq: DateTime
          ne: DateTime
          in: [DateTime!]
          nin: [DateTime!]
          gt: DateTime
          gte: DateTime
          lt: DateTime
          lte: DateTime
          exists: Boolean
        }

        input IdFilter {
          eq: ID
          ne: ID
          in: [ID!]
          nin: [ID!]
          exists: Boolean
        }

        "An entry's own id."
        input EntryIdFilter {
          eq: ID
          ne: ID
          in: [ID!]
          nin: [ID!]
        }

        input IdsFilter {
          contains: [ID!]
          exists: Boolean
        }

        input StringsFilter {
          contains: [String!]
          exists: Boolean
        }

        """;
}
