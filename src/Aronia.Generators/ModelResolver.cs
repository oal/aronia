using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators;

/// <summary>The model after resolution: every type in the manifest, every plain object, and what went wrong.</summary>
internal sealed record ResolvedModel(IReadOnlyList<TypeModel> Types, IReadOnlyList<ObjectModel> Objects, IReadOnlyList<EnumModel> Enums, IReadOnlyList<Diagnostic> Diagnostics)
{
    /// <summary>The interfaces reference and component fields are declared with, by name.</summary>
    public IReadOnlyList<InterfaceModel> Interfaces { get; init; } = [];
}

/// <summary>
/// Resolves what parsing one type at a time can't: the type keys a reference or component field accepts (an interface
/// expands to every type implementing it), which built-in asset types the model uses, and the plain objects the types
/// share.
/// </summary>
internal static class ModelResolver
{
    private const string EntryInterface = "global::Aronia.IEntry";

    private static Diagnostic Error(string? package, string? owner, Location? location, DiagnosticDescriptor descriptor, params object[] args)
    {
        var diagnostic = Diagnostic.Create(descriptor, location, args);
        if (package is null)
        {
            return diagnostic;
        }
        var message = $"{diagnostic.GetMessage(CultureInfo.InvariantCulture)} ({descriptor.Id})";
        if (descriptor.DefaultSeverity == DiagnosticSeverity.Error)
        {
            return Diagnostic.Create(Diagnostics.ContentPackageError, location, owner ?? "?", package, message);
        }
        return Diagnostic.Create(Diagnostics.ContentPackageError, location, descriptor.DefaultSeverity, additionalLocations: null,
            properties: null, owner ?? "?", package, message);
    }

    public static ResolvedModel Resolve(IReadOnlyList<TypeModel> declared, IReadOnlyList<TypeModel> builtIns, IReadOnlyDictionary<string, ExcludedComponent>? excludedComponents = null)
    {
        var diagnostics = new List<Diagnostic>();
        var objects = new Dictionary<string, ObjectModel>(StringComparer.Ordinal);
        foreach (var obj in declared.SelectMany(t => t.Objects))
        {
            objects[obj.FullName] = obj;
        }

        // A built-in asset type is part of the model when a reference names it or an interface it implements.
        var named = new HashSet<string>(
            declared.SelectMany(t => t.Fields).Concat(objects.Values.SelectMany(o => o.Fields))
                .Where(f => f.Kind is "ref" or "refs" or "asset")
                .SelectMany(f => f.TargetSymbols)
                .Where(s => s != EntryInterface),
            StringComparer.Ordinal);
        // The navigation types (redirects, menus) are part of every model that has pages.
        var hasPages = declared.Any(d => d.Kind == "page");
        var included = builtIns
            .Where(b => !b.HasErrors && declared.All(d => d.Key != b.Key) &&
                (b.Implements.Any(named.Contains) || (hasPages && ModelParser.BuiltInNavigationTypes.Contains(b.FullName.Replace("global::", "")))))
            .ToList();
        var candidates = declared.Concat(included).ToList();

        var types = candidates.Select(t => ResolveTreeRules(t with { Fields = ResolveFields(t.Fields, candidates, diagnostics, t.PackageAssembly, t.Name, excludedComponents) }, candidates, diagnostics)).ToList();
        var resolvedObjects = objects.Values
            .Select(o => o with { Fields = ResolveFields(o.Fields, candidates, diagnostics, o.PackageAssembly, o.Name, excludedComponents) })
            .OrderBy(o => o.Name, StringComparer.Ordinal)
            .ToList();

        foreach (var group in resolvedObjects.GroupBy(o => o.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            foreach (var obj in group)
            {
                diagnostics.Add(Error(obj.PackageAssembly, obj.Name, obj.Location?.ToLocation(), Diagnostics.InvalidObject, obj.Name,
                    "another plain object type has the same name; generated front-end types are named after it"));
            }
        }

        // Enums by name: generated front-end types are named after them, so names must be unique.
        var enums = declared.SelectMany(t => t.Enums).GroupBy(e => e.FullName, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.FullName, StringComparer.Ordinal).ToList();
        foreach (var group in enums.GroupBy(e => e.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            foreach (var e in group)
            {
                diagnostics.Add(Error(e.PackageAssembly, e.Name, e.Location?.ToLocation(), Diagnostics.InvalidEnum, e.Name,
                    "another enum type in the model has the same name; generated front-end types are named after it"));
            }
        }

        foreach (var type in types.Where(t => t.Kind == "page"))
        {
            CheckRoute(type, types, diagnostics);
        }
        foreach (var type in types.Where(t => !t.Retired))
        {
            CheckRetired(type, types, diagnostics);
        }
        foreach (var type in types.Where(t => t.StartingContent is not null))
        {
            StartingContentValidator.Validate(type, types, resolvedObjects, enums, diagnostics);
        }
        var matched = CheckMatched(types, resolvedObjects, diagnostics);
        types = [.. matched.Types];
        resolvedObjects = [.. matched.Objects];

        return new ResolvedModel(types, resolvedObjects, enums, diagnostics) { Interfaces = Interfaces(types, resolvedObjects, diagnostics) };
    }

    /// <summary>
    /// The matched-list rules that need the whole model: where [Matched] may stand, whether [Invariant] on an item field
    /// is meaningful, and which site's own types are never in a matched item. A component or plain object type is used
    /// "correctly somewhere" when it is reachable inside a matched item anywhere in the model (not through rich text,
    /// where components are not matched), so a type used in both a matched and an ordinary list gets no outside-list
    /// warning. That warning depends on the whole model, so a package build never reports it and a site never reports it
    /// about a package type. Returns the types with the item meaning of [Invariant] recorded only on standalone component
    /// fields (whose own invariant part already uses <c>localized: false</c>) where the type is an item of a matched list.
    /// </summary>
    internal static (IReadOnlyList<TypeModel> Types, IReadOnlyList<ObjectModel> Objects) CheckMatched(
        IReadOnlyList<TypeModel> types, IReadOnlyList<ObjectModel> objects, List<Diagnostic> diagnostics, string? packageAssembly = null, bool packageBuild = false)
    {
        var typeByKey = types.GroupBy(t => t.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var objectByFullName = objects.GroupBy(o => o.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var owners = new Dictionary<string, IReadOnlyList<FieldModel>>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            owners["t:" + type.Key] = [.. type.Fields];
        }
        foreach (var obj in objectByFullName.Values)
        {
            owners["o:" + obj.FullName] = [.. obj.Fields];
        }

        List<string> ComponentsOf(FieldModel field)
        {
            IReadOnlyList<string> keys = field.TargetKeys.Count > 0 ? [.. field.TargetKeys] : ResolveComponentKeys(field, types);
            return [.. keys.Where(typeByKey.ContainsKey).Select(k => "t:" + k)];
        }

        List<string> ObjectsOf(FieldModel field) =>
            field.ObjectName is { } name && objectByFullName.ContainsKey(name) ? ["o:" + name] : [];

        List<string> ItemsOf(FieldModel field) => field.Kind switch
        {
            "component" or "components" => ComponentsOf(field),
            "object" or "objects" => ObjectsOf(field),
            _ => [],
        };
        List<string> ItemsIncludingRichText(FieldModel field) =>
            field.Kind == "richText" ? ComponentsOf(field) : ItemsOf(field);

        // Types and plain objects that are part of a matched item (components inside rich text are not matched).
        var matchedUsed = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        void Enqueue(string id, HashSet<string> mark)
        {
            if (mark.Add(id))
            {
                queue.Enqueue(id);
            }
        }
        foreach (var fields in owners.Values)
        {
            foreach (var field in fields.Where(f => f.Matched))
            {
                foreach (var id in ItemsOf(field))
                {
                    Enqueue(id, matchedUsed);
                }
            }
        }
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!owners.TryGetValue(id, out var fields))
            {
                continue;
            }
            foreach (var field in fields)
            {
                if (field.Kind == "richText")
                {
                    continue;
                }
                foreach (var inner in ItemsOf(field))
                {
                    Enqueue(inner, matchedUsed);
                }
            }
        }

        // Plain object types used as items of any list (so [Invariant] on their fields may be an item field at all).
        var inList = new HashSet<string>(StringComparer.Ordinal);
        var listQueue = new Queue<string>();
        foreach (var fields in owners.Values)
        {
            foreach (var field in fields.Where(f => f.Kind == "objects"))
            {
                foreach (var id in ObjectsOf(field))
                {
                    if (inList.Add(id))
                    {
                        listQueue.Enqueue(id);
                    }
                }
            }
        }
        while (listQueue.Count > 0)
        {
            var id = listQueue.Dequeue();
            if (!owners.TryGetValue(id, out var fields))
            {
                continue;
            }
            foreach (var field in fields.Where(f => f.Kind is not "richText"))
            {
                foreach (var inner in ItemsOf(field))
                {
                    if (inList.Add(inner))
                    {
                        listQueue.Enqueue(inner);
                    }
                }
            }
        }

        // Plain object types reachable from any component type may be inside an item, even when held by a single component.
        var fromComponent = new HashSet<string>(StringComparer.Ordinal);
        var componentQueue = new Queue<string>();
        var seenOwners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types.Where(t => t.Kind == "component"))
        {
            if (seenOwners.Add("t:" + type.Key))
            {
                componentQueue.Enqueue("t:" + type.Key);
            }
        }
        while (componentQueue.Count > 0)
        {
            var id = componentQueue.Dequeue();
            if (!owners.TryGetValue(id, out var fields))
            {
                continue;
            }
            foreach (var field in fields)
            {
                foreach (var inner in ItemsIncludingRichText(field))
                {
                    if (inner.StartsWith("o:", StringComparison.Ordinal))
                    {
                        fromComponent.Add(inner);
                    }
                    if (seenOwners.Add(inner))
                    {
                        componentQueue.Enqueue(inner);
                    }
                }
            }
        }

        string? PackageOf(string? own) => own ?? packageAssembly;
        void Report(string? package, string owner, Location? location, DiagnosticDescriptor descriptor, params string[] args) =>
            diagnostics.Add(Error(package, owner, location, descriptor, args));
        // ARN0047 depends on the whole model, which a package alone and a site reading a package's types cannot know.
        bool ReportsOutsideList(string? ownerPackage) => !packageBuild && ownerPackage is null;
        const string OnlyEmbedded = "which is only ever embedded: a list inside a matched item is matched already, and a list inside an ordinary item has no counterpart in the other languages, so there is nothing to pair";
        static string WithArticle(string kind) => kind.Length > 0 && "aeiou".Contains(char.ToLowerInvariant(kind[0])) ? $"an {kind}" : $"a {kind}";

        foreach (var type in types)
        {
            var package = PackageOf(type.PackageAssembly);
            var owner = type.Name;
            var isEntryLike = type.Kind is "page" or "entry" or "asset" || (type.Kind == "component" && type.Standalone);
            var hasLanguages = type.Fields.Any(f => f.Localized);
            foreach (var field in type.Fields)
            {
                var path = $"{type.Name}.{field.PropertyName}";
                if (field.Matched)
                {
                    if (field.Kind != "components")
                    {
                        Report(package, owner, field.Location?.ToLocation(), Diagnostics.MatchedMisuse, path,
                            $"it is {WithArticle(field.Kind)} field; [Matched] is for a localized Components<T> field");
                    }
                    else if (isEntryLike)
                    {
                        if (!hasLanguages)
                        {
                            Report(package, owner, field.Location?.ToLocation(), Diagnostics.MatchedMisuse, path,
                                $"'{type.Name}' has no languages (no field is localized), so a matched list has none to keep alike");
                        }
                        else if (!field.Localized)
                        {
                            Report(package, owner, field.Location?.ToLocation(), Diagnostics.MatchedMisuse, path,
                                $"the field isn't localized; mark it [Localized] or make '{type.Name}' localized");
                        }
                    }
                    else
                    {
                        Report(package, owner, field.Location?.ToLocation(), Diagnostics.MatchedMisuse, path,
                            $"it is inside the component type '{type.Name}', {OnlyEmbedded}");
                    }
                }
                if (field.MatchedInvariant && type.Kind == "component" && !type.Standalone && !matchedUsed.Contains("t:" + type.Key) && ReportsOutsideList(type.PackageAssembly))
                {
                    Report(package, owner, field.Location?.ToLocation(), Diagnostics.MatchedInvariantOutsideList, path,
                        $"the component type '{type.Name}' is not an item of any matched list in the model");
                }
            }
        }
        foreach (var obj in objectByFullName.Values)
        {
            var package = PackageOf(obj.PackageAssembly);
            foreach (var field in obj.Fields)
            {
                var path = $"{obj.Name}.{field.PropertyName}";
                if (field.Matched)
                {
                    if (field.Kind != "components")
                    {
                        Report(package, obj.Name, field.Location?.ToLocation(), Diagnostics.MatchedMisuse, path,
                            $"it is {WithArticle(field.Kind)} field; [Matched] is for a localized Components<T> field");
                    }
                    else
                    {
                        Report(package, obj.Name, field.Location?.ToLocation(), Diagnostics.MatchedMisuse, path,
                            $"it is inside the plain object type '{obj.Name}', {OnlyEmbedded}");
                    }
                }
                if (field.MatchedInvariant)
                {
                    if (!inList.Contains("o:" + obj.FullName) && !fromComponent.Contains("o:" + obj.FullName))
                    {
                        Report(package, obj.Name, field.Location?.ToLocation(), Diagnostics.LocalizationMisuse, path,
                            $"fields of plain objects belong to the field that holds them; [Invariant] on one only applies to an item of a list or a component, and '{obj.Name}' is held only directly by an entry, page or asset");
                    }
                    else if (!matchedUsed.Contains("o:" + obj.FullName) && ReportsOutsideList(obj.PackageAssembly))
                    {
                        Report(package, obj.Name, field.Location?.ToLocation(), Diagnostics.MatchedInvariantOutsideList, path,
                            $"the plain object type '{obj.Name}' is not an item of any matched list in the model");
                    }
                }
            }
        }

        var adjustedTypes = types.Select(t =>
        {
            if (t.Kind != "component" || !t.Standalone)
            {
                return t;
            }
            var matchedItem = matchedUsed.Contains("t:" + t.Key);
            return matchedItem
                ? t with { Fields = t.Fields.Select(f => f.InvariantDeclared ? f with { MatchedInvariant = true } : f).ToEquatableArray() }
                : t;
        }).ToList();
        return (adjustedTypes, objects);
    }

    private static List<string> ResolveComponentKeys(FieldModel field, IReadOnlyList<TypeModel> types)
    {
        IReadOnlyList<string> symbols = field.TargetSymbols.Count > 0 ? [.. field.TargetSymbols] : field.TypeArgument is null ? [] : [field.TypeArgument];
        return [.. types.Where(c => c.Kind == "component" && symbols.Any(s => c.FullName == s || c.Implements.Contains(s))).Select(c => c.Key).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The interfaces fields are declared with (every one but <c>IEntry</c>, which is any entry), named by their C# name
    /// (two of one name in different namespaces is ARN0027), with the types implementing them (entry types, or component
    /// types for a component field) and the fields every one of those has with the same key and shape.
    /// </summary>
    private static List<InterfaceModel> Interfaces(List<TypeModel> types, List<ObjectModel> objects, List<Diagnostic> diagnostics)
    {
        var symbols = new Dictionary<string, (string Kind, FieldModel Field, string Owner, string? Package)>(StringComparer.Ordinal);
        var owners = types.SelectMany(t => t.Fields.Select(f => (Field: f, Owner: t.Name, Package: t.PackageAssembly)))
            .Concat(objects.SelectMany(o => o.Fields.Select(f => (Field: f, Owner: o.Name, Package: o.PackageAssembly))));
        foreach (var (field, owner, package) in owners.Where(o => o.Field.Interface is not null))
        {
            var symbol = InterfaceSymbol(field)!;
            if (!symbols.ContainsKey(symbol))
            {
                symbols[symbol] = (field.Kind is "component" or "components" ? "component" : "entry", field, owner, package);
            }
        }
        var result = new List<InterfaceModel>();
        foreach (var group in symbols.GroupBy(s => ShortName(s.Key), StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (group.Count() > 1)
            {
                foreach (var entry in group)
                {
                    var field = entry.Value.Field;
                    diagnostics.Add(Error(entry.Value.Package, entry.Value.Owner, field.Location?.ToLocation(), Diagnostics.NameCollision, group.Key,
                        $"two interfaces are named '{group.Key}' ({string.Join(", ", group.Select(g => Short(g.Key)))}); generated GraphQL and front-end types are named after them"));
                }
                continue;
            }
            var sym = group.First().Key;
            var kind = group.First().Value.Kind;
            var implementing = types.Where(t => (kind == "component" ? t.Kind == "component" : t.IsEntryType) && t.Implements.Contains(sym)).OrderBy(t => t.Key, StringComparer.Ordinal).ToList();
            var shared = implementing.Count == 0 ? [] : implementing[0].Fields
                .Where(f => implementing.All(t => t.Fields.Any(o => SameShape(o, f))))
                .Select(f => f.Key).ToList();
            result.Add(new InterfaceModel(group.Key, kind, implementing.Select(t => t.Key).ToEquatableArray(), shared.ToEquatableArray()));
        }
        return result;
    }

    private static bool SameShape(FieldModel a, FieldModel b) =>
        a.Key == b.Key && a.Kind == b.Kind && a.Format == b.Format && a.EnumName == b.EnumName && a.ObjectName == b.ObjectName && a.ItemKind == b.ItemKind &&
        a.ItemFormat == b.ItemFormat && a.Interface == b.Interface && a.TargetKeys.SequenceEqual(b.TargetKeys);

    /// <summary>The interface symbol a field is declared with, when it is one (set by <see cref="Resolve(FieldModel, List{TypeModel}, List{Diagnostic})"/>).</summary>
    private static string? InterfaceSymbol(FieldModel field) => field.Kind is "component" or "components" ? field.TypeArgument : field.TargetSymbols.FirstOrDefault();

    private static string ShortName(string symbol) => CSharpNames.TypeName(symbol);

    /// <summary>
    /// Expands a page's <c>[ChildTypes&lt;…&gt;]</c> and <c>[ParentTypes&lt;…&gt;]</c> to type keys (a marker interface to
    /// every page type implementing it). Every named type must be a tree page (ARN0005).
    /// </summary>
    private static TypeModel ResolveTreeRules(TypeModel type, List<TypeModel> candidates, List<Diagnostic> diagnostics)
    {
        if (type.Kind != "page")
        {
            return type;
        }
        EquatableArray<string> Expand(EquatableArray<string> symbols, string attribute)
        {
            var keys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var symbol in symbols)
            {
                var matches = candidates.Where(c => c.Implements.Contains(symbol)).ToList();
                var notPages = matches.Where(c => c.Kind != "page" || !c.RouteTokens.Contains("parent")).ToList();
                if (matches.Count == 0 || notPages.Count > 0)
                {
                    diagnostics.Add(Diagnostic.Create(Diagnostics.InvalidTreeRule, type.Location?.ToLocation(), type.Name,
                        matches.Count == 0
                            ? $"[{attribute}] names '{Short(symbol)}', and no page type in the model is or implements it"
                            : $"[{attribute}] names '{Short(symbol)}', and '{notPages[0].Name}' isn't a tree page"));
                    continue;
                }
                keys.UnionWith(matches.Select(m => m.Key));
            }
            return keys.ToEquatableArray();
        }
        return type with
        {
            ChildTypes = type.HasChildRule ? Expand(type.ChildSymbols, "ChildTypes") : default,
            ParentTypes = type.HasParentRule ? Expand(type.ParentSymbols, "ParentTypes") : default,
        };
    }

    /// <summary>
    /// The route pattern's rules that need other types (ARN0009): a mount names a field of a [Singleton] entry type
    /// (without a key) that references tree pages; a reference segment's targets all have the selected field, required
    /// text or slug. A collection (a page that isn't in the tree) can't declare tree rules (ARN0010).
    /// </summary>
    private static void CheckRoute(TypeModel type, List<TypeModel> types, List<Diagnostic> diagnostics)
    {
        void Report(string message) => diagnostics.Add(Error(type.PackageAssembly, type.Name, type.Location?.ToLocation(), Diagnostics.UnsupportedRoutePattern, type.Name, message));
        if (!type.IsTreePage && (type.HasChildRule || type.HasParentRule || type.Leaf))
        {
            diagnostics.Add(Error(type.PackageAssembly, type.Name, type.Location?.ToLocation(), Diagnostics.CollectionWithTreeRules, type.Name,
                type.HasChildRule ? "[ChildTypes<…>]" : type.HasParentRule ? "[ParentTypes<…>]" : "[LeafPage]"));
        }
        foreach (var token in type.RouteTokens)
        {
            var parts = token.Split(':');
            if (parts[0] == "mount" && parts.Length == 3)
            {
                var settings = types.FirstOrDefault(t => t.Key == parts[1]);
                var field = settings?.Fields.FirstOrDefault(f => f.Key == parts[2]);
                if (settings is not { Singleton: true, SingletonKey: null })
                {
                    Report($"the mount's settings type '{parts[1]}' must be a [Singleton] entry type in the model (without a Key)");
                }
                else if (field is not { Kind: "ref" } || field.TargetKeys.Count == 0 ||
                    field.TargetKeys.Any(k => types.FirstOrDefault(t => t.Key == k) is not { IsTreePage: true }))
                {
                    Report($"'{parts[1]}.{parts[2]}' must be a Ref<T> to tree pages, so the collection is mounted under a page");
                }
            }
            else if (parts[0] == "ref" && parts.Length == 3)
            {
                var field = type.Fields.FirstOrDefault(f => f.Key == parts[1]);
                foreach (var target in field?.TargetKeys ?? default)
                {
                    var targetType = types.FirstOrDefault(t => t.Key == target);
                    if (targetType?.Fields.FirstOrDefault(f => f.Key == parts[2]) is not { Kind: "text" or "slug", Required: true })
                    {
                        Report($"the reference segment's target '{target}' needs '{parts[2]}' as a required text or slug field");
                    }
                }
            }
        }
    }

    internal static IReadOnlyList<Diagnostic> RetiredDiagnostics(IReadOnlyList<TypeModel> types)
    {
        var diagnostics = new List<Diagnostic>();
        var list = types.ToList();
        foreach (var type in list.Where(t => !t.Retired))
        {
            CheckRetired(type, list, diagnostics);
        }
        return diagnostics;
    }

    /// <summary>
    /// Retired fields and types that new content of the type can't do without (ARN0040): nobody can set the field or create an entry of
    /// the type, so what needs it can't be published, or created for a singleton's key. A retired type gets no new content, so it
    /// needs nothing itself.
    /// <para>The rule is written twice: its twin is <c>RetiredNeeds</c> in Aronia.Core, which says the same in a schema plan, for a
    /// manifest applied without this. A change to one is a change to both; the ARN0040 theories in <c>ModelGeneratorTests</c> run both
    /// over the same models.</para>
    /// </summary>
    private static void CheckRetired(TypeModel type, List<TypeModel> types, List<Diagnostic> diagnostics)
    {
        void Report(TypeModel? holder, string key, string need)
        {
            if (holder?.Fields.FirstOrDefault(f => f.Key == key) is { Retired: true } field)
            {
                diagnostics.Add(Error(holder.PackageAssembly, holder.Name, field.Location?.ToLocation(), Diagnostics.RetiredNeeded, field.PropertyName, "set it", need));
            }
        }
        void ReportType(TypeModel retired, string need) =>
            diagnostics.Add(Error(retired.PackageAssembly, retired.Name, retired.Location?.ToLocation(), Diagnostics.RetiredNeeded, retired.Name, "create one", need));
        // The types a reference can point to when every one of them is retired, so it can't point to anything new; else none.
        List<TypeModel> AllRetired(TypeModel holder, string key)
        {
            var targets = types.Where(t => holder.Fields.Any(f => f.Key == key && f.TargetKeys.Contains(t.Key))).ToList();
            return targets.TrueForAll(t => t.Retired) ? targets : [];
        }
        const string Fix = "Take it out of the pattern (the old URLs redirect), or remove [Retired].";
        // A date can be more than one segment.
        foreach (var parts in type.RouteTokens.Select(t => t.Split(':')).GroupBy(p => string.Join(":", p.Take(p[0] == "field" ? 2 : 3))).Select(g => g.First()))
        {
            switch (parts[0])
            {
                case "field" or "ref":
                    Report(type, parts[1], $"the route pattern of '{type.Name}' uses it: a page without a value can't be published, and no new page can have one. {Fix}");
                    if (parts[0] == "field")
                    {
                        break;
                    }
                    foreach (var target in AllRetired(type, parts[1]))
                    {
                        ReportType(target, $"the route pattern of '{type.Name}' takes a segment from the entry its '{parts[1]}' points to, which can only be of a retired type: a page can't be published without one that exists already. {Fix}");
                    }
                    foreach (var target in types.Where(t => !t.Retired && type.Fields.Any(f => f.Key == parts[1] && f.TargetKeys.Contains(t.Key))))
                    {
                        Report(target, parts[2], $"the route pattern of '{type.Name}' takes a segment from it: a page that refers to a '{target.Name}' without a value can't be published, and no new '{target.Name}' can have one. {Fix}");
                    }
                    break;
                case "mount":
                    if (types.FirstOrDefault(t => t.Key == parts[1]) is not { } settings)
                    {
                        break;
                    }
                    if (settings.Retired)
                    {
                        ReportType(settings, $"the route pattern of '{type.Name}' mounts its pages under the page its '{parts[2]}' points to: in a site without one none can be published. {Fix}");
                        break;
                    }
                    Report(settings, parts[2], $"the route pattern of '{type.Name}' mounts its pages under the page it points to: in a site where it is empty none can be published. {Fix}");
                    foreach (var target in AllRetired(settings, parts[2]))
                    {
                        ReportType(target, $"the route pattern of '{type.Name}' mounts its pages under the page '{settings.Name}' points to in '{parts[2]}', which can only be of a retired type: in a site without one that exists already none can be published. {Fix}");
                    }
                    break;
            }
        }
        if (type.SingletonKey is { } singletonKey)
        {
            Report(type, singletonKey, $"it is the Key of the singleton '{type.Name}': no new one can be created. Remove [Retired], or retire the type.");
        }
    }

    private static EquatableArray<FieldModel> ResolveFields(EquatableArray<FieldModel> fields, List<TypeModel> candidates, List<Diagnostic> diagnostics,
        string? packageAssembly, string? owner, IReadOnlyDictionary<string, ExcludedComponent>? excludedComponents = null) =>
        fields.Select(f => Resolve(f, candidates, diagnostics, packageAssembly, owner, excludedComponents)).ToEquatableArray();

    private static FieldModel Resolve(FieldModel field, List<TypeModel> candidates, List<Diagnostic> diagnostics, string? packageAssembly, string? owner,
        IReadOnlyDictionary<string, ExcludedComponent>? excludedComponents = null)
    {
        if (field.BuiltIn)
        {
            return field;
        }
        if (excludedComponents is { Count: > 0 })
        {
            var directly = field.TargetSymbols.Items.Concat(field.TypeArgument is null ? [] : new[] { field.TypeArgument })
                .FirstOrDefault(excludedComponents.ContainsKey);
            if (directly is not null)
            {
                var leftOut = excludedComponents[directly];
                diagnostics.Add(Diagnostic.Create(Diagnostics.InvalidContentPackageSetting, (field.Location ?? leftOut.Location)?.ToLocation(),
                    $"[ContentModel(Except = [typeof({leftOut.Name})])]",
                    $"the field '{owner}.{field.PropertyName}' names the left-out component type '{leftOut.Name}' directly; put the type in an interface or keep it included"));
                return field with { TargetKeys = default, Interface = null };
            }
        }
        if (field.Kind == "richText" && field.TargetSymbols.Count == 0)
        {
            return field;
        }
        switch (field.Kind)
        {
            case "ref" or "refs" or "asset":
            {
                var symbol = field.TargetSymbols.FirstOrDefault();
                var component = candidates.FirstOrDefault(c => c.Kind == "component" && c.FullName == symbol);
                if (component is not null)
                {
                    diagnostics.Add(Error(packageAssembly, owner, field.Location?.ToLocation(), Diagnostics.InvalidReferenceTarget, field.PropertyName,
                        $"'{component.Name}' is a component type; put it in a Component<T> or Components<T> field (standalone components are referenced from there)"));
                    return field;
                }
                var keys = candidates
                    .Where(c => (field.Kind == "asset" ? c.Kind == "asset" : c.IsEntryType) && c.Implements.Contains(symbol!))
                    .Select(c => c.Key)
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList();
                // An optional reference to an interface in a package's type may have no target in this site's model: the
                // field stays in the manifest with no targets, and every write to it is refused for having no allowed type.
                if (keys.Count == 0 && (field.PackageAssembly is null || field.Required || !field.TargetIsInterface))
                {
                    diagnostics.Add(Error(field.PackageAssembly ?? packageAssembly, owner, field.Location?.ToLocation(), Diagnostics.InvalidReferenceTarget, field.PropertyName,
                        $"no {(field.Kind == "asset" ? "asset" : "content")} type in the model is or implements '{Short(symbol)}'"));
                }
                // Declared with an interface (not a type, and not IEntry, which is any entry): the manifest names it.
                var isInterface = symbol is not null && symbol != EntryInterface && candidates.All(c => c.FullName != symbol);
                return field with { TargetKeys = keys.ToEquatableArray(), Interface = isInterface ? ShortName(symbol!) : null };
            }
            case "component" or "components" or "richText":
            {
                var explicitSet = field.TargetSymbols.Count > 1 || (field.TargetSymbols.Count == 1 && field.TargetSymbols[0] != field.TypeArgument);
                List<TypeModel> allowed;
                if (explicitSet)
                {
                    allowed = [];
                    foreach (var symbol in field.TargetSymbols)
                    {
                        var type = candidates.FirstOrDefault(c => c.Kind == "component" && c.FullName == symbol);
                        if (type is null || !type.Implements.Contains(field.TypeArgument ?? "global::Aronia.IComponent"))
                        {
                            diagnostics.Add(Error(packageAssembly, owner, field.Location?.ToLocation(), Diagnostics.EmptyComponentUnion, field.PropertyName,
                                $"[AllowComponents] names '{Short(symbol)}', which isn't a component type assignable to '{Short(field.TypeArgument ?? "global::Aronia.IComponent")}'"));
                            continue;
                        }
                        allowed.Add(type);
                    }
                }
                else
                {
                    allowed = [.. candidates.Where(c => c.Kind == "component" && c.Implements.Contains(field.TypeArgument!))];
                }
                if (allowed.Count == 0)
                {
                    if (excludedComponents is { Count: > 0 })
                    {
                        var wanted = field.TypeArgument is { } typeArgument ? Short(typeArgument) : string.Join(", ", field.TargetSymbols.Items.Select(Short));
                        diagnostics.Add(Diagnostic.Create(Diagnostics.InvalidContentPackageSetting, field.Location?.ToLocation(),
                            "[ContentModel(Except = …)]",
                            $"leaving component types out leaves the field '{owner}.{field.PropertyName}' with no component types implementing '{wanted}'; keep one of the left-out component types, or add a component type of your own that implements it"));
                    }
                    else
                    {
                        diagnostics.Add(Error(packageAssembly, owner, field.Location?.ToLocation(), Diagnostics.EmptyComponentUnion, field.PropertyName,
                            $"no component type implements '{Short(field.TypeArgument)}'"));
                    }
                }
                // Components<ISection> (not an explicit set, nor IComponent itself): the manifest names the interface.
                var named = field.Kind != "richText" && !explicitSet && field.TypeArgument is { } argument && argument != "global::Aronia.IComponent"
                    && candidates.All(c => c.FullName != argument);
                return field with
                {
                    TargetKeys = allowed.Select(t => t.Key).OrderBy(k => k, StringComparer.Ordinal).ToEquatableArray(),
                    Interface = named ? ShortName(field.TypeArgument!) : null,
                };
            }
            default:
                return field;
        }
    }

    private static string Short(string? symbol) => symbol?.Replace("global::", "") ?? "?";
}
