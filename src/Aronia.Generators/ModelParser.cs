using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Aronia.Generators;

/// <summary>A field's default value as the manifest records it.</summary>
internal sealed record FieldDefault(string Kind, string? Text, EquatableArray<FieldDefault> Items = default)
{
    public static readonly FieldDefault None = new("null", null);
    public static readonly FieldDefault EmptyRichText = new("richTextEmpty", null);
    public static readonly FieldDefault EmptyList = new("emptyList", null);

    /// <summary>A plain object at its fields' defaults (<c>= new()</c>); <see cref="Text"/> is the object type's full name.</summary>
    public static FieldDefault Object(string fullName) => new("object", fullName);

    /// <summary>A non-empty list's item defaults, in order.</summary>
    public static FieldDefault List(EquatableArray<FieldDefault> items) => items.Count == 0 ? EmptyList : new("list", null, items);
}

/// <summary>
/// A field as the generator reads it. Reference and component targets are symbol names here (the type argument, or
/// the <c>[AllowComponents]</c> types); <see cref="ModelResolver"/> turns them into type keys once every type is known.
/// </summary>
internal sealed record FieldModel(
    string Key,
    string PropertyName,
    string Kind,
    string? Format,
    string Accessor,
    bool Required,
    bool Nullable,
    bool ClrNullable,
    FieldDefault Default,
    int? MaxLength,
    int? MinLength,
    double? Minimum,
    double? Maximum,
    bool BuiltIn,
    bool Localized = false,
    string? TypeArgument = null,
    EquatableArray<string> TargetSymbols = default,
    EquatableArray<string> TargetKeys = default,
    string? ObjectName = null,
    int? MaxItems = null,
    string? Pattern = null,
    bool Unique = false,
    LocationInfo? Location = null,
    string? EnumName = null,
    string? ItemKind = null,
    string? ItemFormat = null,
    string? ItemAccessor = null,
    string? ItemType = null,
    string? Permission = null,
    EquatableArray<string> AllowedNodes = default,
    EquatableArray<string> AllowedMarks = default,
    bool AllowDeclared = false,
    EquatableArray<string> RenamedFrom = default,
    bool Retired = false,
    bool Filterable = false,
    bool Sortable = false,
    string? Searchable = null,
    string? Interface = null,
    bool PersonalData = false,
    string? PersonalDataPlaceholder = null,
    EditorModel? Editor = null,
    bool NoStega = false,
    EquatableArray<string> Visibility = default,
    // A partial computed property's type as C# writes it: the generator makes its getter.
    string? GuardedType = null,
    bool Matched = false,
    bool MatchedInvariant = false,
    // [Invariant] on a standalone component type's field: its item meaning is recorded only where the type is an item of a matched list.
    bool InvariantDeclared = false);

/// <summary>
/// A field's editor attributes (<c>[Display]</c>, <c>[Hidden]</c>, <c>[ReadOnly]</c>, <c>[MultiLine]</c>): what the admin
/// shows, recorded in the manifest only when declared. A <c>[Format]</c> goes in the field's (or its items') format.
/// </summary>
internal sealed record EditorModel(string? Label, string? Description, string? Group, int? Order, bool Hidden, bool ReadOnly, bool MultiLine, string? Placeholder = null)
{
    public bool IsEmpty => Label is null && Description is null && Group is null && Order is null && !Hidden && !ReadOnly && !MultiLine && Placeholder is null;
}

/// <summary>
/// An interface a reference or component field is declared with (<c>Ref&lt;IPage&gt;</c>, <c>Components&lt;ISection&gt;</c>):
/// its C# name, whether entries or components implement it, the types that do, and the fields they all share (the same
/// key and shape), recorded in the manifest so GraphQL (an interface or a union) and front-end types can name it.
/// </summary>
internal sealed record InterfaceModel(string Name, string Kind, EquatableArray<string> Types, EquatableArray<string> Fields);

/// <summary>An enum type used by a field: its members' keys (camelCase names) and their rename history.</summary>
internal sealed record EnumModel(
    string Name,
    string FullName,
    EquatableArray<EnumMemberModel> Members,
    LocationInfo? Location,
    string? PackageAssembly = null);

internal sealed record EnumMemberModel(string Key, string Name, EquatableArray<string> RenamedFrom, string? Label = null, LocationInfo? Location = null);

/// <summary>A plain object type (a record with fields and no type key, such as <c>SeoMeta</c>).</summary>
internal sealed record ObjectModel(
    string Name,
    string FullName,
    EquatableArray<FieldModel> Fields,
    LocationInfo? Location,
    string? PackageAssembly = null);

internal sealed record TypeModel(
    string Key,
    string Kind,
    string Name,
    string FullName,
    string? TitleField,
    EquatableArray<string> RouteTokens,
    EquatableArray<FieldModel> Fields,
    EquatableArray<DiagnosticInfo> Diagnostics,
    LocationInfo? Location,
    bool Localized = false,
    bool Standalone = false,
    string? AssetKind = null,
    EquatableArray<string> Implements = default,
    EquatableArray<ObjectModel> Objects = default,
    bool BuiltIn = false,
    EquatableArray<EnumModel> Enums = default,
    EquatableArray<FieldModel> Computed = default,
    EquatableArray<string> ChildSymbols = default,
    EquatableArray<string> ParentSymbols = default,
    bool HasChildRule = false,
    bool HasParentRule = false,
    bool Leaf = false,
    EquatableArray<string> AllowedSites = default,
    bool IsTerm = false,
    EquatableArray<string> ChildTypes = default,
    EquatableArray<string> ParentTypes = default,
    bool Singleton = false,
    string? SingletonKey = null,
    bool Redirects = false,
    EquatableArray<string> RenamedFrom = default,
    bool Retired = false,
    string? Plural = null,
    string? Label = null,
    string? Description = null,
    EquatableArray<string> Visibility = default,
    bool WriteMode = false,
    bool IsRecord = false,
    JObject? StartingContent = null,
    LocationInfo? StartingContentLocation = null,
    EquatableArray<StartingContentSite> StartingContentSites = default,
    string? PackageAssembly = null)
{
    /// <summary>A page whose route pattern follows its tree parent.</summary>
    public bool IsTreePage => Kind == "page" && RouteTokens.Contains("parent");

    public bool HasErrors => Diagnostics.Any(d => d.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);

    /// <summary>A type whose instances are entries: pages, entries, assets and standalone component types.</summary>
    public bool IsEntryType => Kind is "page" or "entry" or "asset";
}

internal sealed record SiteModel(
    string Id,
    EquatableArray<string> Locales,
    string UrlStrategy,
    string? Namespace,
    string ClassName,
    EquatableArray<DiagnosticInfo> Diagnostics,
    LocationInfo? Location,
    EquatableArray<FallbackModel> Fallbacks = default,
    bool FallbacksDeclared = false,
    string FallbackRouting = "none",
    bool FieldFallback = false,
    string? Label = null)
{
    public bool HasErrors => Diagnostics.Any(d => d.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);
}

/// <summary>One locale's fallback chain (the locales after it, in order).</summary>
internal sealed record FallbackModel(string Locale, EquatableArray<string> Chain);

internal sealed record ModelMarker(string? Namespace, string ClassName, string FullName, LocationInfo? Location)
{
    /// <summary>The image presets declared on the model class (<c>[ImagePreset]</c>), by name.</summary>
    public EquatableArray<PresetModel> Presets { get; init; } = default;

    /// <summary>The package assemblies named by <c>[ContentModel(Include = typeof(…))]</c>.</summary>
    public EquatableArray<ContentInclude> Includes { get; init; } = default;

    /// <summary>The package component types left out by <c>[ContentModel(Except = […])]</c>.</summary>
    public EquatableArray<ContentExclude> Excludes { get; init; } = default;

    /// <summary>The package types limited to sites by <c>[AllowedIn(typeof(…), typeof(Site)…)]</c> on the model class.</summary>
    public EquatableArray<ContentAllowed> Allowed { get; init; } = default;

    /// <summary>What was wrong with the <c>[ContentModel]</c> and <c>[AllowedIn]</c> declarations.</summary>
    public EquatableArray<DiagnosticInfo> Diagnostics { get; init; } = default;
}

/// <summary>A package type named to <c>[ContentModel(Include = typeof(…))]</c>: where to find it and where it was named.</summary>
internal sealed record ContentInclude(string TypeName, string MetadataName, string AssemblyName, LocationInfo? Location);

/// <summary>A package component type named to <c>[ContentModel(Except = […])]</c>.</summary>
internal sealed record ContentExclude(string TypeName, string MetadataName, string FullName, string AssemblyName, LocationInfo? Location);

/// <summary>A left-out component type the model resolver can name when a field names it directly.</summary>
internal sealed record ExcludedComponent(string Name, LocationInfo? Location);

/// <summary>A package type named to <c>[AllowedIn]</c> on the model class, limited to the sites named with it.</summary>
internal sealed record ContentAllowed(string TypeName, string MetadataName, string FullName, string AssemblyName, EquatableArray<string> Sites, LocationInfo? Location);

/// <summary>What the package step reads: the included and excluded types and sites named by the model class.</summary>
internal sealed record PackageInput(EquatableArray<ContentInclude> Includes, EquatableArray<ContentExclude> Excludes, EquatableArray<ContentAllowed> Allowed);

/// <summary>A package assembly: its prefix, name and whether its types are being read from metadata or built in its own project.</summary>
internal sealed record PackageInfo(string Prefix, string AssemblyName, bool Metadata, LocationInfo? PrefixLocation = null);

/// <summary>
/// The types of one package assembly that its rules apply to: content types of any kind, types implementing IEntry or
/// IComponent, their package bases, and the enums and plain objects reachable from their fields. The package's build and
/// a site that names it both decide membership this way.
/// </summary>
internal sealed class PackageScope
{
    private readonly HashSet<INamedTypeSymbol> _types;

    public PackageScope(IAssemblySymbol assembly, HashSet<INamedTypeSymbol> types, IReadOnlyList<INamedTypeSymbol> contentTypes)
    {
        Assembly = assembly;
        _types = types;
        ContentTypes = contentTypes;
    }

    public IAssemblySymbol Assembly { get; }

    public IReadOnlyCollection<INamedTypeSymbol> Types => _types;

    public IReadOnlyList<INamedTypeSymbol> ContentTypes { get; }

    public bool Contains(ITypeSymbol? type) => type is INamedTypeSymbol named && _types.Contains(named.OriginalDefinition);

    public bool Contains(INamedTypeSymbol type) => _types.Contains(type.OriginalDefinition);
}

/// <summary>What the package step reads: the package types in the order of their declarations, errors, the package assemblies and the left-out types.</summary>
internal sealed record PackageReadResult(EquatableArray<TypeModel> Types, EquatableArray<DiagnosticInfo> Diagnostics,
    EquatableArray<string> Assemblies = default, EquatableArray<string> Excluded = default);

/// <summary>A visibility group (<c>[assembly: VisibilityGroup]</c>): its name, labels and earlier names.</summary>
internal sealed record GroupModel(string Name, string? Label, string? Description, EquatableArray<string> RenamedFrom, LocationInfo? Location);

/// <summary>The model assembly's visibility groups, and what was wrong with their declarations.</summary>
internal sealed record GroupsModel(EquatableArray<GroupModel> Groups, EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>A named image preset.</summary>
internal sealed record PresetModel(string Name, int Width, int Height, string Fit, EquatableArray<string> Formats);

/// <summary>Reads content types and sites from symbols into equatable pipeline models.</summary>
internal static class ModelParser
{
    public const string PageAttribute = "Aronia.PageAttribute";
    public const string EntryAttribute = "Aronia.EntryAttribute";
    public const string ComponentAttribute = "Aronia.ComponentAttribute";
    public const string AssetAttribute = "Aronia.AssetAttribute";
    public const string SiteAttribute = "Aronia.SiteAttribute";
    public const string VisibilityAttribute = "Aronia.VisibilityAttribute";
    public const string VisibilityGroupAttribute = "Aronia.VisibilityGroupAttribute";
    public const string ContentModelAttribute = "Aronia.ContentModelAttribute";
    public const string ContentPackageAttribute = "Aronia.ContentPackageAttribute";
    public const string DefaultAttribute = "Aronia.DefaultAttribute";

    /// <summary>The built-in asset types, included in a manifest when a field references them.</summary>
    public static readonly string[] BuiltInAssetTypes = ["Aronia.Assets.Image", "Aronia.Assets.Video", "Aronia.Assets.Audio", "Aronia.Assets.File"];

    private static readonly Regex KeyPattern = new(@"^[a-z][A-Za-z0-9]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex SiteIdPattern = new(@"^[a-z][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex LocalePattern = new(@"^[a-z]{2,3}(-[A-Za-z0-9]{2,8})*\z", RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> AssetInterfaces = new(StringComparer.Ordinal)
    {
        ["Aronia.IImage"] = "image",
        ["Aronia.IVideo"] = "video",
        ["Aronia.IAudio"] = "audio",
        ["Aronia.IFile"] = "file",
    };

    public static TypeModel ParseType(INamedTypeSymbol type, AttributeData attribute, Compilation compilation, bool builtIn = false,
        PackageInfo? package = null, HashSet<string>? allowedAssemblies = null, Dictionary<string, PackageScope>? packageScopes = null)
    {
        package ??= builtIn ? null : ReadPackage(compilation.Assembly, metadata: false);
        allowedAssemblies ??= new HashSet<string>(StringComparer.Ordinal) { compilation.Assembly.Name };
        packageScopes ??= new Dictionary<string, PackageScope>(StringComparer.Ordinal);
        var diagnostics = new List<DiagnosticInfo>();
        var location = type.Locations.FirstOrDefault();
        foreach (var misplaced in type.GetAttributes().Where(a => a.AttributeClass is { IsGenericType: false } c && c.ToDisplayString() == "Aronia.AllowedInAttribute"))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting,
                misplaced.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? location, "[AllowedIn(typeof(…), typeof(…))]",
                "it goes on the class that implements IContentModel, naming the package type and the sites that allow it"));
        }
        var attributeName = attribute.AttributeClass?.ToDisplayString();
        var kind = attributeName switch
        {
            PageAttribute => "page",
            ComponentAttribute => "component",
            AssetAttribute => "asset",
            _ => "entry",
        };
        var isPage = kind == "page";
        var key = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? "" : "";

        if (!KeyPattern.IsMatch(key))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidKey, location, key));
        }
        if (package is not null)
        {
            CheckPackageType(type, compilation, package, diagnostics, location);
            if (kind == "page")
            {
                ReportPackage(diagnostics, location, type.Name, package, "page types can't come from a package");
            }
            if (!IsPackageKey(package.Prefix, key))
            {
                ReportPackage(diagnostics, location, type.Name, package,
                    $"its key '{key}' doesn't start with the package prefix '{package.Prefix}' (a key is the prefix itself or the prefix followed by an uppercase letter)");
            }
            if (IsGenericTypeOrNestedInGeneric(type))
            {
                ReportPackage(diagnostics, location, type.Name, package,
                    "a generic type or a type nested in a generic type can't come from a package: declare a concrete content type");
            }
            if (type.IsAbstract || type.IsStatic)
            {
                ReportPackage(diagnostics, location, type.Name, package,
                    "a package content type must be concrete, so the site's generated code can construct it");
            }
        }
        if (package is null)
        {
            CheckPackageBaseChain(type, compilation, diagnostics, packageScopes, location);
            CheckPackageFieldRedeclarations(type, compilation, diagnostics, location);
        }

        if (type.GetAttributes().Count(a => a.AttributeClass?.ToDisplayString() is PageAttribute or EntryAttribute or ComponentAttribute or AssetAttribute) > 1)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.WrongInterface, location, type.Name, "Page], [Entry], [Component] and [Asset", "only one of them"));
        }

        string? assetKind = null;
        switch (kind)
        {
            case "page" when !ImplementsPageOfSelf(type):
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.WrongInterface, location, type.Name, "Page", $"Aronia.IPage<{type.Name}>"));
                break;
            case "entry" when !Implements(type, "Aronia.IEntry") || Implements(type, "Aronia.IPage") || Implements(type, "Aronia.IAsset"):
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.WrongInterface, location, type.Name, "Entry", "Aronia.IEntry (and not IPage or an asset interface; use [Page] or [Asset] for those)"));
                break;
            case "component" when !Implements(type, "Aronia.IComponent") || Implements(type, "Aronia.IEntry"):
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.WrongInterface, location, type.Name, "Component", "Aronia.IComponent (and not IEntry)"));
                break;
            case "asset":
                var kinds = AssetInterfaces.Where(a => Implements(type, a.Key)).Select(a => a.Value).ToList();
                if (kinds.Count != 1 || Implements(type, "Aronia.IPage"))
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.WrongInterface, location, type.Name, "Asset", "exactly one of Aronia.IImage, IVideo, IAudio or IFile"));
                }
                assetKind = kinds.FirstOrDefault();
                break;
        }

        var hasPublicParameterless = type.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public);
        var hasAccessibleParameterless = type.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);
        var constructible = !type.IsAbstract && !type.IsStatic && type.TypeParameters.Length == 0 && hasAccessibleParameterless;
        if (!constructible && package is null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.NotConstructible, location, type.Name));
        }
        else if (package is { Metadata: true } && (!constructible || !hasPublicParameterless))
        {
            ReportPackage(diagnostics, location, type.Name, package,
                "it needs the public parameterless constructor the compiler makes: remove its declared constructor or primary constructor and give each field its auto-property initializer or [Default(…)], or use a static factory method instead");
        }

        var standalone = kind == "component" &&
            attribute.NamedArguments.FirstOrDefault(a => a.Key == "Standalone").Value.Value is true;
        var plural = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Plural").Value.Value as string;
        if (plural is not null && !KeyPattern.IsMatch(plural))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidKey, location, plural));
        }

        // A standalone component type can exist as a shared entry, so it is localized like an entry type; embedded, its
        // fields belong to the part of the field that holds it either way.
        var localized = HasAttribute(type, "Aronia.LocalizedAttribute");
        if (localized && kind == "component" && !standalone)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.LocalizationMisuse, location, type.Name,
                "a component type's fields belong to the field that holds the component; localize that field instead (only a Standalone component type, which can be an entry, is localized)"));
            localized = false;
        }

        var display = ReadDisplay(type, type.Name, diagnostics);
        if (display is { Group: not null } or { Order: not null } or { Placeholder: not null })
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, display.Location, "Display", type.Name,
                "a type takes a Name and a Description; Group, Order and Placeholder are for its fields, so put them on the fields"));
        }

        var fields = new List<FieldModel>();
        if (isPage)
        {
            fields.Add(new FieldModel("slug", "Slug", "slug", null, "slug", Required: true, Nullable: false, ClrNullable: false,
                FieldDefault.None, null, null, null, null, BuiltIn: true, Localized: localized));
        }

        // A term type (ITerm<T>) has a built-in optional parent: another term of its type, for hierarchical taxonomies.
        var isTerm = type.AllInterfaces.Any(i => i.OriginalDefinition.ToDisplayString() == "Aronia.ITerm<TSelf>");
        if (isTerm && kind != "entry")
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.WrongInterface, location, type.Name, kind == "page" ? "Page" : kind == "asset" ? "Asset" : "Component",
                "Aronia.ITerm<T> only on an [Entry] type (terms aren't pages, assets or components)"));
        }
        if (isTerm)
        {
            fields.Add(new FieldModel("parent", "Parent", "ref", null, "ref", Required: false, Nullable: true, ClrNullable: true,
                FieldDefault.None, null, null, null, null, BuiltIn: true, TargetKeys: new[] { key }.ToEquatableArray()));
        }

        var objects = new Dictionary<string, ObjectModel>(StringComparer.Ordinal);
        var enums = new Dictionary<string, EnumModel>(StringComparer.Ordinal);
        string? titleField = null;
        foreach (var property in FieldProperties(type))
        {
            var context = new FieldContext(compilation, diagnostics, objects, kind == "component" && !standalone ? null : localized, ImmutableStack<string>.Empty,
                InComponent: kind == "component", Enums: enums, AllowedAssemblies: allowedAssemblies, Package: package, DeclaringTypeName: type.Name,
                PackageScopes: packageScopes);
            var field = ParseField(property, context);
            if (field is null)
            {
                continue;
            }

            if (isPage && field.Key == "slug")
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ReservedKey, property.Locations.FirstOrDefault(), "slug", type.Name, "every page has a built-in slug field"));
                continue;
            }
            if ((kind != "component" || standalone) && field.Key == "id")
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ReservedKey, property.Locations.FirstOrDefault(), "id", type.Name, "every entry has its id, which queries filter on as id"));
                continue;
            }
            if (isTerm && field.Key == "parent")
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ReservedKey, property.Locations.FirstOrDefault(), "parent", type.Name, "every term type has a built-in parent field"));
                continue;
            }

            if (HasAttribute(property, "Aronia.TitleAttribute"))
            {
                if (field.Kind != "text")
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidTitle, property.Locations.FirstOrDefault(), $"[Title] is on '{property.Name}', which isn't a text field"));
                }
                else if (titleField is not null)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidTitle, property.Locations.FirstOrDefault(), $"'{type.Name}' has more than one [Title] field"));
                }
                else
                {
                    titleField = field.Key;
                }
            }

            fields.Add(field);
        }
        if (package is null && IsInCompilation(type, compilation))
        {
            CheckFieldDeclarations(type, compilation, diagnostics, location);
            if (ConstructorAssignmentChecker.HasConstructors(type, compilation))
            {
                ConstructorAssignmentChecker.Check(type, compilation, fields, diagnostics);
            }
        }

        var routeTokens = ImmutableArray<string>.Empty;
        if (isPage)
        {
            routeTokens = ParseRoute(type, compilation, fields, diagnostics, package is { Metadata: true });
        }

        // [Singleton]: one entry per site (per value of its key field when it names one).
        var singletonAttribute = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Aronia.SingletonAttribute");
        string? singletonKey = null;
        if (singletonAttribute is not null)
        {
            if (kind is not ("entry" or "page"))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSingleton, location, type.Name, "only entry and page types can be singletons"));
            }
            if (singletonAttribute.NamedArguments.FirstOrDefault(a => a.Key == "Key").Value.Value is string keyName)
            {
                var keyField = fields.FirstOrDefault(f => f.Key == keyName);
                if (keyField is not { Kind: "text", Required: true, Localized: false })
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSingleton, location, type.Name,
                        $"Key = \"{keyName}\" must name a required, invariant text field of the type"));
                }
                singletonKey = keyName;
            }
        }

        // Computed properties: get-only, evaluated from the fields when the entry is published.
        var computed = new List<FieldModel>();
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsStatic && HasOwnAttribute(p, "Aronia.ComputedAttribute")))
        {
            if (property.SetMethod is not null || property.DeclaredAccessibility != Accessibility.Public)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidComputed, property.Locations.FirstOrDefault(), property.Name,
                    "a computed property is public and get-only (public int ReadingMinutes => …)"));
                continue;
            }
            if (kind is not ("page" or "entry" or "asset"))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidComputed, property.Locations.FirstOrDefault(), property.Name,
                    "only entry types have computed properties (they are computed when the entry is published)"));
                continue;
            }
            var context = new FieldContext(compilation, diagnostics, objects, null, ImmutableStack<string>.Empty, Enums: enums, Computed: true,
                AllowedAssemblies: allowedAssemblies, Package: package, DeclaringTypeName: type.Name, PackageScopes: packageScopes);
            if (ParseField(property, context) is not { } field)
            {
                continue;
            }
            if (package is not null)
            {
                if (field.Visibility.Count > 0)
                {
                    ReportPackage(diagnostics, property.Locations.FirstOrDefault(), $"{type.Name}.{property.Name}", package,
                        "a computed value with a visibility can't come from a package");
                    continue;
                }
            }
            else if (property.IsPartialDefinition || field.Visibility.Count > 0)
            {
                // Its getter would otherwise be code that runs for every reader of an instance (docs/spec/04-schema.md#computed-values-rules).
                if (GuardProblem(type, property, compilation) is { } problem)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidComputed, property.Locations.FirstOrDefault(), property.Name, problem));
                    continue;
                }
                field = field with { GuardedType = CSharpNames.FullName(property.Type, includeNullableReferenceTypeModifier: true) };
            }
            if (fields.Any(f => f.Key == field.Key))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidComputed, property.Locations.FirstOrDefault(), property.Name, $"a field already has the key '{field.Key}'"));
                continue;
            }
            computed.Add(field);
        }

        // Tree rules (pages only) and the sites the type is allowed in.
        var childSymbols = GenericAttributeArguments(type, "Aronia.ChildTypesAttribute<");
        var parentSymbols = GenericAttributeArguments(type, "Aronia.ParentTypesAttribute<");
        var hasChildRule = HasGenericAttribute(type, "Aronia.ChildTypesAttribute<");
        var hasParentRule = HasGenericAttribute(type, "Aronia.ParentTypesAttribute<");
        var leaf = HasAttribute(type, "Aronia.LeafPageAttribute");
        if ((hasChildRule || hasParentRule || leaf) && !isPage)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidTreeRule, location, type.Name, "only pages are placed in a site's tree"));
        }
        if (leaf && hasChildRule)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.LeafWithChildren, location, type.Name));
        }
        var allowedSites = new List<string>();
        if (package is null)
        {
            foreach (var siteType in type.GetAttributes()
                .Where(a => a.AttributeClass is { IsGenericType: true } c && c.OriginalDefinition.ToDisplayString().StartsWith("Aronia.AllowedInAttribute<", StringComparison.Ordinal))
                .SelectMany(a => a.AttributeClass!.TypeArguments))
            {
                if (!SymbolEqualityComparer.Default.Equals(siteType.ContainingAssembly, compilation.Assembly))
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, siteType.Name,
                        "a type's [AllowedIn<T>] names a site declared in another assembly; declare sites in the site's model assembly"));
                    continue;
                }
                var site = siteType.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == SiteAttribute);
                if (site?.ConstructorArguments.FirstOrDefault().Value is string siteId && !allowedSites.Contains(siteId))
                {
                    allowedSites.Add(siteId);
                }
            }
        }
        if (kind == "component")
        {
            // A component belongs to the entry that holds it; a standalone one's entry is shared.
            allowedSites.Clear();
        }

        // An asset's bytes are its invariant AssetBlob field "blob"; no other type has one.
        var blobs = fields.Where(f => f.Kind == "blob").ToList();
        if (kind == "asset" ? blobs.Count != 1 || blobs[0].Key != "blob" : blobs.Count > 0)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.WrongInterface, location, type.Name, kind == "asset" ? "Asset" : kind == "page" ? "Page" : kind == "component" ? "Component" : "Entry",
                kind == "asset" ? "one AssetBlob property named Blob ([Invariant] public AssetBlob? Blob { get; init; })" : "no AssetBlob property (only asset types hold blobs)"));
        }

        // [Title] only names a field: on anything else (a computed or get-only property) it would do nothing.
        // (A field property the parser refused has its own diagnostic already.)
        var fieldNames = new HashSet<string>(FieldProperties(type).Select(p => p.Name), StringComparer.Ordinal);
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>().Where(p => HasOwnAttribute(p, "Aronia.TitleAttribute") && !fieldNames.Contains(p.Name)))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidTitle, property.Locations.FirstOrDefault(), HasAttribute(property, "Aronia.ComputedAttribute")
                ? $"[Title] is on '{property.Name}', a computed property: the title is a text field's value (without [Title], the first text field with one)"
                : $"[Title] is on '{property.Name}', which isn't a field (a public property with a getter and an init or set accessor)"));
        }

        // A type whose entries editors pick and list, without [Title]: they are named by its first text field with a value.
        if (!builtIn && titleField is null && singletonAttribute is null && (kind is "page" or "entry" || (kind == "component" && standalone)))
        {
            var named = fields.Where(f => f.Kind == "text" && !f.BuiltIn && !f.Retired && f.Visibility.Count == 0 && f.Permission is null).Select(f => $"'{f.PropertyName}'").ToList();
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.NoTitle, location, named.Count > 0
                ? $"'{type.Name}' has no [Title] field: its entries are named by the first of {string.Join(", ", named)} with a value. Mark the field that names them with [Title] to choose it."
                : $"'{type.Name}' has no [Title] field and no text field every reader gets, so its entries are untitled in the admin, the pickers and listings. Add a text field marked [Title]."));
        }

        // Read before the diagnostics are copied into the model: what is wrong with it is among them.
        var visibility = ReadVisibility(type, kind, location, diagnostics);
        var writeMode = ReadWriteMode(type, kind, fields, diagnostics);
        var startingContent = StartingContentParser.Parse(type, compilation, fields, computed, diagnostics, package is { Metadata: true });
        if (package is not null && type.GetMembers("StartingContent").Any(m => m.IsStatic))
        {
            ReportPackage(diagnostics, location, type.Name, package, "starting content can't come from a package");
        }
        var reported = package is { Metadata: true }
            ? diagnostics.Select(d => WrapPackageDiagnostic(d, type.Name, package.AssemblyName)).ToList()
            : diagnostics;

        return new TypeModel(
            key,
            kind,
            type.Name,
            CSharpNames.FullName(type),
            titleField,
            routeTokens.ToEquatableArray(),
            fields.ToEquatableArray(),
            reported.ToEquatableArray(),
            LocationInfo.From(location),
            localized,
            standalone,
            assetKind,
            ImplementedNames(type).ToEquatableArray(),
            objects.Values.OrderBy(o => o.FullName, StringComparer.Ordinal).ToEquatableArray(),
            builtIn,
            enums.Values.OrderBy(e => e.FullName, StringComparer.Ordinal).ToEquatableArray(),
            computed.ToEquatableArray(),
            childSymbols.ToEquatableArray(),
            parentSymbols.ToEquatableArray(),
            hasChildRule,
            hasParentRule,
            leaf,
            allowedSites.ToEquatableArray(),
            isTerm,
            Singleton: singletonAttribute is not null,
            SingletonKey: singletonKey,
            Redirects: type.ToDisplayString() == "Aronia.Navigation.Redirect",
            RenamedFrom: type.GetAttributes()
                .Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.RenamedFromAttribute" && a.ConstructorArguments.Length == 1)
                .Select(a => a.ConstructorArguments[0].Value as string)
                .OfType<string>()
                .ToEquatableArray(),
            Retired: HasAttribute(type, "Aronia.RetiredAttribute"),
            Plural: plural,
            Label: display?.Name,
            Description: display?.Description,
            Visibility: visibility.ToEquatableArray(),
            WriteMode: writeMode,
            IsRecord: type.IsRecord,
            StartingContent: startingContent.Content,
            StartingContentLocation: startingContent.Location,
            StartingContentSites: startingContent.Sites,
            PackageAssembly: package is { Metadata: true } ? package.AssemblyName : null);
    }

    /// <summary>
    /// Whether the admin opens the type in write mode (<c>[WriteMode]</c>): only an entry or a page type, and only one with a
    /// place to write in, a text, rich-text or component-list field the form shows outside a group (ARN0039 otherwise).
    /// </summary>
    private static bool ReadWriteMode(INamedTypeSymbol type, string kind, List<FieldModel> fields, List<DiagnosticInfo> diagnostics)
    {
        var attribute = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Aronia.WriteModeAttribute");
        if (attribute is null)
        {
            return false;
        }
        var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? type.Locations.FirstOrDefault();
        if (kind is not ("page" or "entry"))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidWriteMode, location, type.Name,
                $"it is {(kind == "asset" ? "an asset" : "a component")} type; write mode lays out entry and page types"));
            return false;
        }
        var places = fields.Where(f => !f.BuiltIn && !f.Retired && f.Kind is "text" or "richText" or "components" &&
            f.Editor is not { Hidden: true } && f.Editor?.Group is null);
        if (!places.Any())
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidWriteMode, location, type.Name,
                "it has no text, rich-text or component-list field outside a group to write in; leave one ungrouped ([Display(Group = …)] makes a field a chip)"));
            return false;
        }
        return true;
    }

    /// <summary>
    /// A type's minimum visibility (<c>[Visibility]</c>): the names as declared, sorted, or none. Only entry types take one;
    /// whether the names are declared groups is checked once every group is known (<see cref="CheckVisibility"/>).
    /// </summary>
    private static List<string> ReadVisibility(INamedTypeSymbol type, string kind, Location? location, List<DiagnosticInfo> diagnostics)
    {
        var attribute = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == VisibilityAttribute);
        if (attribute is null)
        {
            return [];
        }
        var names = attribute.ConstructorArguments.FirstOrDefault() is { Kind: TypedConstantKind.Array, IsNull: false } array
            ? array.Values.Select(v => v.Value as string).OfType<string>().ToList()
            : [];
        if (kind == "component")
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidVisibility, location, type.Name,
                "[Visibility] goes on entry types (pages, entries, assets); a component is read with the entry that holds it"));
            return [];
        }
        if (names.Count == 0 || names.Contains("public"))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidVisibility, location, type.Name,
                "a type's minimum names signedIn or visibility groups (public is every type's default, so leave the attribute out)"));
            return [];
        }
        if (names.Contains("signedIn") && names.Count > 1)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidVisibility, location, type.Name,
                "signedIn already admits every group; name it alone, or name the groups"));
            return [];
        }
        return names.Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>The visibility groups the model assembly declares (<c>[assembly: VisibilityGroup]</c>), sorted by name.</summary>
    public static GroupsModel ParseGroups(Compilation compilation)
    {
        var groups = new List<GroupModel>();
        var diagnostics = new List<DiagnosticInfo>();
        foreach (var attribute in compilation.Assembly.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == VisibilityGroupAttribute))
        {
            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation();
            if (attribute.ConstructorArguments.FirstOrDefault().Value is not string name)
            {
                continue;
            }
            string? Named(string key) => attribute.NamedArguments.FirstOrDefault(a => a.Key == key).Value.Value as string;
            var renamed = attribute.NamedArguments.FirstOrDefault(a => a.Key == "RenamedFrom").Value is { Kind: TypedConstantKind.Array, IsNull: false } array
                ? array.Values.Select(v => v.Value as string).OfType<string>().ToList()
                : [];
            if (!Aronia.VisibilityGroupNames.IsDeclaredName(name))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidVisibility, location, $"[VisibilityGroup(\"{name}\")]",
                    "a group's name has 1 to 64 ASCII characters: a lowercase letter, then letters, digits and hyphens (public, signedIn and nobody are reserved)"));
                continue;
            }
            if (groups.Any(g => g.Name == name))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidVisibility, location, $"[VisibilityGroup(\"{name}\")]", "the group is declared more than once"));
                continue;
            }
            groups.Add(new GroupModel(name, Named("Label"), Named("Description"), renamed.ToEquatableArray(), LocationInfo.From(location)));
        }
        foreach (var group in groups)
        {
            foreach (var old in group.RenamedFrom)
            {
                if (groups.Any(g => g.Name == old))
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidVisibility, group.Location?.ToLocation(), $"[VisibilityGroup(\"{group.Name}\")]",
                        $"it was renamed from '{old}', which is still declared"));
                }
            }
        }
        return new GroupsModel(groups.OrderBy(g => g.Name, StringComparer.Ordinal).ToEquatableArray(), diagnostics.ToEquatableArray());
    }

    /// <summary>The model's visibility rules that need every group: each type's minimum names <c>signedIn</c> or declared groups.</summary>
    public static IEnumerable<Diagnostic> CheckVisibility(IEnumerable<TypeModel> types, GroupsModel groups)
    {
        var declared = new HashSet<string>(groups.Groups.Select(g => g.Name), StringComparer.Ordinal) { "signedIn" };
        Diagnostic Make(TypeModel type, string owner, LocationInfo? location, string message)
        {
            var diagnostic = Diagnostic.Create(Diagnostics.InvalidVisibility, location?.ToLocation(), owner, message);
            if (type.PackageAssembly is null)
            {
                return diagnostic;
            }
            var original = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            return Diagnostic.Create(Diagnostics.ContentPackageError, location?.ToLocation(), type.Name, type.PackageAssembly,
                $"{original} ({Diagnostics.InvalidVisibility.Id})");
        }
        foreach (var type in types)
        {
            foreach (var name in type.Visibility.Where(n => !declared.Contains(n)))
            {
                yield return Make(type, type.Name, type.Location,
                    $"[Visibility] names '{name}', which isn't a declared visibility group (declare it with [assembly: VisibilityGroup(\"{name}\")])");
            }
            foreach (var field in type.Fields.Concat(type.Computed).Where(f => f.Visibility.Count > 0))
            {
                if (type.Kind == "component")
                {
                    yield return Make(type, field.PropertyName, field.Location,
                        "[Visibility] goes on an entry type's own fields, not on a component's (it is read with the entry that holds it)");
                    continue;
                }
                if (field.Key == type.TitleField)
                {
                    yield return Make(type, field.PropertyName, field.Location,
                        "the title can't have a visibility (every listing, reference and tree reads it)");
                    continue;
                }
                if (type.RouteTokens.Any(t => t == field.Key || t == "field:" + field.Key || t.StartsWith("field:" + field.Key + ":", StringComparison.Ordinal)
                    || t.StartsWith("ref:" + field.Key + ":", StringComparison.Ordinal)))
                {
                    yield return Make(type, field.PropertyName, field.Location,
                        "a field the route pattern uses can't have a visibility (the page's URL shows it)");
                    continue;
                }
                foreach (var name in field.Visibility.Where(n => n != "nobody" && !declared.Contains(n)))
                {
                    yield return Make(type, field.PropertyName, field.Location,
                        $"[Visibility] names '{name}', which isn't a declared visibility group (declare it with [assembly: VisibilityGroup(\"{name}\")])");
                }
            }
        }
    }

    /// <summary>The formats <c>[Format]</c> takes (Aronia.TextFormats); the core checks values against the same set.</summary>
    private static readonly string[] TextFormats = ["email", "url", "color"];

    /// <summary>A <c>[Display]</c> as declared: its texts, and its group and order when they were set.</summary>
    private sealed record DisplayInfo(string? Name, string? Description, string? Group, int? Order, Location? Location, string? Placeholder = null);

    /// <summary>Reads <c>Aronia.DisplayAttribute</c> from a symbol (an empty text is reported and left out).</summary>
    private static DisplayInfo? ReadDisplay(ISymbol symbol, string owner, List<DiagnosticInfo> diagnostics)
    {
        var attribute = EffectiveAttributes(symbol).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Aronia.DisplayAttribute");
        if (attribute is null)
        {
            return null;
        }
        var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? symbol.Locations.FirstOrDefault();
        var name = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
        string? description = null, group = null, placeholder = null;
        int? order = null;
        foreach (var named in attribute.NamedArguments)
        {
            switch (named.Key)
            {
                case "Name":
                    name = named.Value.Value as string;
                    break;
                case "Description":
                    description = named.Value.Value as string;
                    break;
                case "Group":
                    group = named.Value.Value as string;
                    break;
                case "Placeholder":
                    placeholder = named.Value.Value as string;
                    break;
                case "Order":
                    order = named.Value.Value as int?;
                    break;
            }
        }
        string? Text(string? value, string member)
        {
            if (value is not null && value.Trim().Length == 0)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, location, "Display", owner, $"its {member} is empty; leave it out to show the key"));
                return null;
            }
            return value;
        }
        return new DisplayInfo(Text(name, "Name"), Text(description, "Description"), Text(group, "Group"), order, location, Text(placeholder, "Placeholder"));
    }

    /// <summary>The editor attributes on a property that aren't <c>[Display]</c>, by name, for diagnostics.</summary>
    private static IEnumerable<string> EditorHints(IPropertySymbol property) =>
        EffectiveAttributes(property)
            .Select(a => a.AttributeClass?.ToDisplayString())
            .Where(n => n is "Aronia.HiddenAttribute" or "Aronia.ReadOnlyAttribute" or "Aronia.MultiLineAttribute" or "Aronia.FormatAttribute")
            .Select(n => n!.Substring("Aronia.".Length, n.Length - "Aronia.".Length - "Attribute".Length));

    private static List<string> GenericAttributeArguments(INamedTypeSymbol type, string prefix) =>
        [.. type.GetAttributes()
            .Where(a => a.AttributeClass is { IsGenericType: true } c && c.OriginalDefinition.ToDisplayString().StartsWith(prefix, StringComparison.Ordinal))
            .SelectMany(a => a.AttributeClass!.TypeArguments)
            .Select(t => CSharpNames.FullName(t))
            .Distinct(StringComparer.Ordinal)];

    private static bool HasGenericAttribute(INamedTypeSymbol type, string prefix) =>
        type.GetAttributes().Any(a => a.AttributeClass is { IsGenericType: true } c && c.OriginalDefinition.ToDisplayString().StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>The built-in navigation types, part of every model with page types.</summary>
    public static readonly string[] BuiltInNavigationTypes = ["Aronia.Navigation.Redirect", "Aronia.Navigation.Menu", "Aronia.Navigation.MenuItem"];

    /// <summary>Parses the built-in asset and navigation types from Aronia.Abstractions' metadata.</summary>
    public static EquatableArray<TypeModel> ParseBuiltIns(Compilation compilation)
    {
        var result = new List<TypeModel>();
        foreach (var name in BuiltInAssetTypes.Concat(BuiltInNavigationTypes))
        {
            var symbol = compilation.GetTypeByMetadataName(name);
            var attribute = symbol?.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() is AssetAttribute or EntryAttribute or ComponentAttribute);
            if (symbol is not null && attribute is not null)
            {
                result.Add(ParseType(symbol, attribute, compilation, builtIn: true) with { Location = null });
            }
        }
        return result.ToEquatableArray();
    }

    public static SiteModel ParseSite(INamedTypeSymbol type, AttributeData attribute)
    {
        var diagnostics = new List<DiagnosticInfo>();
        var location = type.Locations.FirstOrDefault();
        foreach (var misplaced in type.GetAttributes().Where(a => a.AttributeClass is { IsGenericType: false } c && c.ToDisplayString() == "Aronia.AllowedInAttribute"))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting,
                misplaced.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? location, "[AllowedIn(typeof(…), typeof(…))]",
                "it goes on the class that implements IContentModel, naming the package type and the sites that allow it"));
        }
        var id = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? "" : "";
        var locales = attribute.ConstructorArguments.Length > 1 && attribute.ConstructorArguments[1].Kind == TypedConstantKind.Array
            ? attribute.ConstructorArguments[1].Values.Select(v => v.Value as string ?? "").ToList()
            : [];

        if (!SiteIdPattern.IsMatch(id))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id, "a site id starts with a lowercase letter and contains only lowercase letters, digits and hyphens"));
        }
        if (locales.Count == 0)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id, "declare at least one locale, for example [Site(\"main\", \"en\")]"));
        }
        foreach (var locale in locales.Where(l => !LocalePattern.IsMatch(l)))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id, $"'{locale}' isn't a valid locale code (such as en or nb-NO)"));
        }
        if (locales.Distinct(StringComparer.Ordinal).Count() != locales.Count)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id, "a locale is listed more than once"));
        }
        if (!Implements(type, "Aronia.ISite"))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id, $"'{type.Name}' must implement Aronia.ISite"));
        }
        if (!IsPartial(type) || type.ContainingType is not null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id, $"'{type.Name}' must be a top-level partial class"));
        }
        // A site's name for people (the admin's site switcher); its id stays what every API names.
        var siteDisplay = ReadDisplay(type, type.Name, diagnostics);
        if (siteDisplay is { } display && (display.Description is not null || display.Group is not null || display.Order is not null || display.Placeholder is not null))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, display.Location, "Display", type.Name,
                "a site takes a name only ([Display(\"Docs\")]); Description, Group, Order and Placeholder are for content types and fields"));
        }

        var strategyValue = attribute.NamedArguments.FirstOrDefault(a => a.Key == "UrlStrategy").Value.Value as int? ?? 0;
        var strategy = strategyValue switch
        {
            1 => "singleLocale",
            2 => "localePrefix",
            3 => "localePrefixExceptDefault",
            4 => "hostPerLocale",
            _ => locales.Count <= 1 ? "singleLocale" : "localePrefix",
        };
        if (strategy == "singleLocale" && locales.Count > 1)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id, "UrlStrategy.SingleLocale needs exactly one locale"));
        }

        // Fallback chains: declared per locale, or the default locale for every other locale.
        var declared = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var fallback in type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.FallbackAttribute"))
        {
            var locale = fallback.ConstructorArguments.Length > 0 ? fallback.ConstructorArguments[0].Value as string ?? "" : "";
            var chain = fallback.ConstructorArguments.Length > 1 && fallback.ConstructorArguments[1].Kind == TypedConstantKind.Array
                ? fallback.ConstructorArguments[1].Values.Select(v => v.Value as string ?? "").ToList()
                : [];
            if (!locales.Contains(locale))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id, $"[Fallback] names '{locale}', which isn't one of the site's locales"));
                continue;
            }
            if (declared.ContainsKey(locale))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id, $"'{locale}' has more than one [Fallback]"));
                continue;
            }
            var bad = chain.FirstOrDefault(l => !locales.Contains(l) || l == locale);
            if (bad is not null || chain.Distinct(StringComparer.Ordinal).Count() != chain.Count)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidSite, location, id,
                    $"the fallback chain of '{locale}' must list other locales of the site, each once{(bad is null ? "" : $" ('{bad}' isn't one)")}"));
                continue;
            }
            declared[locale] = chain;
        }
        var fallbackRouting = (attribute.NamedArguments.FirstOrDefault(a => a.Key == "FallbackRouting").Value.Value as int? ?? 0) switch
        {
            1 => "redirect",
            2 => "canonical",
            _ => "none",
        };
        var fieldFallback = attribute.NamedArguments.FirstOrDefault(a => a.Key == "FieldFallback").Value.Value is true;
        var fallbacks = locales.Select(l => new FallbackModel(l,
            (declared.TryGetValue(l, out var chain) ? chain : l == locales.FirstOrDefault() ? [] : [locales[0]]).ToEquatableArray()));

        return new SiteModel(
            id,
            locales.ToEquatableArray(),
            strategy,
            type.ContainingNamespace.IsGlobalNamespace ? null : CSharpNames.Namespace(type.ContainingNamespace),
            type.Name,
            diagnostics.ToEquatableArray(),
            LocationInfo.From(location),
            fallbacks.ToEquatableArray(),
            declared.Count > 0,
            fallbackRouting,
            fieldFallback,
            siteDisplay?.Name);
    }

    public static ModelMarker? ParseMarker(INamedTypeSymbol type)
    {
        if (!Implements(type, "Aronia.IContentModel") || type.ContainingType is not null || !IsPartial(type))
        {
            return null;
        }
        var includes = new List<ContentInclude>();
        var excludes = new List<ContentExclude>();
        var allowed = new List<ContentAllowed>();
        var includeDiagnostics = new List<DiagnosticInfo>();
        foreach (var attribute in type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == ContentModelAttribute))
        {
            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? type.Locations.FirstOrDefault();
            var named = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Include");
            var hasInclude = named.Key is not null || attribute.ConstructorArguments.Length == 1;
            var value = named.Key is not null ? named.Value : attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0] : default;
            if (!hasInclude || value.IsNull)
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentModelInclude, location, "T",
                    "Include must name a type of a package assembly, such as Include = typeof(IFormInput)"));
                continue;
            }
            if (value.Kind != TypedConstantKind.Type || value.Value is not INamedTypeSymbol included || included.ContainingAssembly is not { } assembly)
            {
                var namedType = value.Value is ITypeSymbol symbol ? symbol.ToDisplayString() : value.ToCSharpString();
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentModelInclude, location, namedType,
                    $"it names '{namedType}', which isn't a class, record, struct, interface or enum of a package assembly"));
                continue;
            }
            if (!IsPubliclyAccessible(included))
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentModelInclude, location, included.Name,
                    $"it isn't public in assembly '{assembly.Name}'; Include names any public type of the package's assembly"));
                continue;
            }
            if (!includes.Any(i => i.MetadataName == MetadataName(included) && i.AssemblyName == assembly.Name))
            {
                includes.Add(new ContentInclude(included.Name, MetadataName(included), assembly.Name, LocationInfo.From(location)));
            }
        }

        foreach (var attribute in type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == ContentModelAttribute))
        {
            if (attribute.NamedArguments.FirstOrDefault(a => a.Key == "Except") is not { Key: "Except" } except)
            {
                continue;
            }
            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? type.Locations.FirstOrDefault();
            if (except.Value.IsNull || except.Value.Kind != TypedConstantKind.Array)
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, "[ContentModel(Except = …)]",
                    "Except must be an array of the package's component types, such as Except = [typeof(EmailInput)]"));
                continue;
            }
            foreach (var item in except.Value.Values)
            {
                if (item.Kind != TypedConstantKind.Type || item.Value is not INamedTypeSymbol excluded || excluded.ContainingAssembly is not { } excludedAssembly)
                {
                    var namedType = item.Value is ITypeSymbol symbol ? symbol.ToDisplayString() : item.ToCSharpString();
                    includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, "[ContentModel(Except = …)]",
                        $"it names '{namedType}', which isn't a type of a package assembly"));
                    continue;
                }
                var metadata = MetadataName(excluded);
                if (excludedAssembly.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ContentPackageAttribute) is false)
                {
                    includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, "[ContentModel(Except = …)]",
                        $"it names '{excluded.Name}' from assembly '{excludedAssembly.Name}', which isn't a content package ([assembly: ContentPackage])"));
                    continue;
                }
                if (!IsPubliclyAccessible(excluded))
                {
                    includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, "[ContentModel(Except = …)]",
                        $"it names '{excluded.Name}', which isn't public in assembly '{excludedAssembly.Name}'"));
                    continue;
                }
                if (!includes.Any(i => i.AssemblyName == excludedAssembly.Name))
                {
                    includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, "[ContentModel(Except = …)]",
                        $"it names '{excluded.Name}' in assembly '{excludedAssembly.Name}', which isn't included by [ContentModel(Include = typeof(…))] as a content package"));
                    continue;
                }
                var excludedAttribute = ContentAttributeOf(excluded);
                if (excludedAttribute is null || excludedAttribute.AttributeClass?.ToDisplayString() != ComponentAttribute)
                {
                    var kind = excludedAttribute?.AttributeClass?.ToDisplayString() switch
                    {
                        PageAttribute => "page",
                        EntryAttribute => "entry",
                        AssetAttribute => "asset",
                        ComponentAttribute => "component",
                        _ => "unknown",
                    };
                    var described = kind == "unknown" ? "not a content type of the package"
                        : kind is "entry" or "asset" ? $"an {kind} type" : $"a {kind} type";
                    includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, "[ContentModel(Except = …)]",
                        $"{excluded.Name} is {described}; only component types can be left out"));
                    continue;
                }
                if (!excludes.Any(e => e.MetadataName == metadata && e.AssemblyName == excludedAssembly.Name))
                {
                    excludes.Add(new ContentExclude(excluded.Name, metadata, CSharpNames.FullName(excluded), excludedAssembly.Name, LocationInfo.From(location)));
                }
            }
        }

        foreach (var attribute in type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.AllowedInAttribute"))
        {
            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? type.Locations.FirstOrDefault();
            var arguments = attribute.ConstructorArguments;
            var first = arguments.FirstOrDefault();
            if (first.Kind != TypedConstantKind.Type || first.Value is not INamedTypeSymbol packageType || packageType.ContainingAssembly is not { } assembly)
            {
                var namedType = first.Value is ITypeSymbol symbol ? symbol.ToDisplayString() : first.ToCSharpString();
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, "[AllowedIn]", $"its first argument '{namedType}' isn't a type"));
                continue;
            }
            var attributeText = $"[AllowedIn(typeof({packageType.Name}), …)]";
            if (assembly.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ContentPackageAttribute) is false)
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                    $"it names '{packageType.Name}' from assembly '{assembly.Name}', which isn't a content package ([assembly: ContentPackage])"));
                continue;
            }
            if (!IsPubliclyAccessible(packageType))
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                    $"it names '{packageType.Name}', which isn't public in assembly '{assembly.Name}'"));
                continue;
            }
            if (!includes.Any(i => i.AssemblyName == assembly.Name))
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                    $"it names '{packageType.Name}' from package '{assembly.Name}', which isn't included by [ContentModel(Include = typeof(…))]"));
                continue;
            }
            var contentAttribute = ContentAttributeOf(packageType);
            if (contentAttribute is null)
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                    $"it names '{packageType.Name}', which isn't a content type of the package"));
                continue;
            }
            var metadata = MetadataName(packageType);
            if (contentAttribute.AttributeClass?.ToDisplayString() == ComponentAttribute)
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                    $"it names the component type '{packageType.Name}': a component belongs to the entry that holds it and can't be limited to sites; leave it out with [ContentModel(Except = [typeof({packageType.Name})])] if the site doesn't want it"));
                continue;
            }
            if (excludes.Any(e => e.MetadataName == metadata && e.AssemblyName == assembly.Name))
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                    $"it names '{packageType.Name}', which is left out by [ContentModel(Except = [typeof({packageType.Name})])]"));
                continue;
            }
            var siteConstants = arguments.Skip(1)
                .SelectMany(c => c.Kind == TypedConstantKind.Array ? c.Values : [c])
                .ToList();
            if (siteConstants.Count == 0)
            {
                includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                    $"it names no site; name at least one of the model's sites (such as typeof(MainSite)), or leave the attribute out to allow '{contentAttribute.ConstructorArguments.FirstOrDefault().Value as string ?? packageType.Name}' in every site"));
                continue;
            }
            var sites = new List<string>();
            var bad = false;
            foreach (var siteConstant in siteConstants)
            {
                if (siteConstant.Kind != TypedConstantKind.Type || siteConstant.Value is not INamedTypeSymbol site || site.ContainingAssembly is not { } siteAssembly)
                {
                    var namedType = siteConstant.Value is ITypeSymbol symbol ? symbol.ToDisplayString() : siteConstant.ToCSharpString();
                    includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                        $"it names '{namedType}', which isn't a site type"));
                    bad = true;
                    continue;
                }
                var siteAttribute = site.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == SiteAttribute);
                if (!Implements(site, "Aronia.ISite") || siteAttribute is null || !SymbolEqualityComparer.Default.Equals(siteAssembly, type.ContainingAssembly))
                {
                    includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                        $"it names '{site.Name}', which isn't a site declared with [Site] in this model"));
                    bad = true;
                    continue;
                }
                if (siteAttribute.ConstructorArguments.FirstOrDefault().Value is not string siteId || siteId.Length == 0)
                {
                    includeDiagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentPackageSetting, location, attributeText,
                        $"the site '{site.Name}' has no valid [Site] id"));
                    bad = true;
                    continue;
                }
                if (!sites.Contains(siteId, StringComparer.Ordinal))
                {
                    sites.Add(siteId);
                }
            }
            if (bad)
            {
                continue;
            }
            var existing = allowed.FindIndex(a => a.MetadataName == metadata && a.AssemblyName == assembly.Name);
            if (existing >= 0)
            {
                var merged = allowed[existing].Sites.Concat(sites).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToEquatableArray();
                allowed[existing] = allowed[existing] with { Sites = merged };
            }
            else
            {
                allowed.Add(new ContentAllowed(packageType.Name, metadata, CSharpNames.FullName(packageType), assembly.Name,
                    sites.OrderBy(s => s, StringComparer.Ordinal).ToEquatableArray(), LocationInfo.From(location)));
            }
        }

        var presets = new List<PresetModel>();
        foreach (var attribute in type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.ImagePresetAttribute"))
        {
            if (attribute.ConstructorArguments.FirstOrDefault().Value is not string name || presets.Any(p => p.Name == name))
            {
                continue;
            }
            int Named(string key) => attribute.NamedArguments.FirstOrDefault(a => a.Key == key).Value.Value is int value ? value : 0;
            var fit = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Fit").Value.Value is int f ? f : 0;
            var formats = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Formats").Value is { Kind: TypedConstantKind.Array, IsNull: false } array
                ? array.Values.Select(v => v.Value is int i ? i switch { 1 => "jpeg", 2 => "png", 3 => "avif", _ => "webp" } : "webp").Distinct().ToList()
                : [];
            presets.Add(new PresetModel(name, Named("Width"), Named("Height"), fit switch { 1 => "contain", 2 => "fill", 3 => "inside", _ => "cover" },
                (formats.Count == 0 ? ["webp", "jpeg"] : formats).ToEquatableArray()));
        }
        return new ModelMarker(
            type.ContainingNamespace.IsGlobalNamespace ? null : CSharpNames.Namespace(type.ContainingNamespace),
            type.Name,
            CSharpNames.FullName(type),
            LocationInfo.From(type.Locations.FirstOrDefault()))
        {
            Presets = presets.OrderBy(p => p.Name, StringComparer.Ordinal).ToEquatableArray(),
            Includes = includes.ToEquatableArray(),
            Excludes = excludes.ToEquatableArray(),
            Allowed = allowed.OrderBy(a => a.AssemblyName, StringComparer.Ordinal).ThenBy(a => a.MetadataName, StringComparer.Ordinal).ToEquatableArray(),
            Diagnostics = includeDiagnostics.ToEquatableArray(),
        };
    }

    /// <summary>The metadata name of a type (<c>Namespace.Outer+Inner</c>), for <see cref="IAssemblySymbol.GetTypeByMetadataName"/>.</summary>
    private static string MetadataName(INamedTypeSymbol type)
    {
        var name = type.MetadataName;
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            name = outer.MetadataName + "+" + name;
        }
        var parts = new List<string>();
        for (var ns = type.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
        {
            parts.Insert(0, ns.Name);
        }
        return parts.Count == 0 ? name : string.Join(".", parts) + "." + name;
    }

    /// <summary>The package declaration on an assembly, or null when it has none.</summary>
    public static PackageInfo? ReadPackage(IAssemblySymbol assembly, bool metadata)
    {
        var attribute = assembly.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ContentPackageAttribute);
        var prefix = attribute?.ConstructorArguments.FirstOrDefault().Value as string ?? "";
        var location = attribute?.ApplicationSyntaxReference?.GetSyntax().GetLocation();
        return attribute is null ? null : new PackageInfo(prefix, assembly.Name, metadata, LocationInfo.From(location));
    }

    /// <summary>Whether a package prefix is a valid key itself.</summary>
    internal static bool IsValidPackagePrefix(string prefix) => KeyPattern.IsMatch(prefix);

    /// <summary>Whether a type key starts with its package's prefix: the prefix itself, or the prefix followed by an uppercase letter.</summary>
    internal static bool IsPackageKey(string prefix, string key) =>
        key == prefix || (key.Length > prefix.Length && key.StartsWith(prefix, StringComparison.Ordinal) && key[prefix.Length] is >= 'A' and <= 'Z');

    /// <summary>A syntax node in this compilation, and no syntax for a tree that belongs to another compilation (a compilation reference).</summary>
    internal static T? SyntaxIn<T>(Compilation compilation, IEnumerable<SyntaxReference> references) where T : SyntaxNode
    {
        foreach (var reference in references)
        {
            var node = reference.GetSyntax();
            if (node is T typed && compilation.SyntaxTrees.Contains(node.SyntaxTree))
            {
                return typed;
            }
        }
        return null;
    }

    /// <summary>Syntax nodes of a kind in this compilation; nodes from another compilation (a compilation reference) are left out.</summary>
    internal static IEnumerable<T> SyntaxesIn<T>(Compilation compilation, IEnumerable<SyntaxReference> references) where T : SyntaxNode
    {
        foreach (var reference in references)
        {
            var node = reference.GetSyntax();
            if (node is T typed && compilation.SyntaxTrees.Contains(node.SyntaxTree))
            {
                yield return typed;
            }
        }
    }

    /// <summary>The semantic model for a node's tree when the tree belongs to this compilation; null otherwise.</summary>
    internal static SemanticModel? SemanticModelOf(Compilation compilation, SyntaxNode node) =>
        compilation.SyntaxTrees.Contains(node.SyntaxTree) ? compilation.GetSemanticModel(node.SyntaxTree) : null;

    private static bool HasContentPackage(IAssemblySymbol? assembly) =>
        assembly is not null && assembly.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ContentPackageAttribute);

    /// <summary>The content contracts whose declaring assemblies are Aronia's own, looked up by symbol, never by assembly name.</summary>
    private static readonly string[] ContractSymbols =
    [
        "Aronia.IEntry", "Aronia.IPage", "Aronia.IPage`1", "Aronia.IComponent", "Aronia.IAsset",
        "Aronia.IContentModel", "Aronia.ISite", "Aronia.ITerm`1",
        "Aronia.IEntryReference", "Aronia.IAssetReference", "Aronia.IComponentValue",
    ];

    private static HashSet<IAssemblySymbol> AroniaAssemblies(Compilation compilation)
    {
        var result = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
        foreach (var name in ContractSymbols)
        {
            var symbol = compilation.GetTypeByMetadataName(name);
            if (symbol?.ContainingAssembly is { } assembly && !SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly))
            {
                result.Add(assembly);
            }
        }
        return result;
    }

    private static bool IsGenericTypeOrNestedInGeneric(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.TypeParameters.Length > 0 || current.IsGenericType)
            {
                return true;
            }
        }
        return false;
    }

    private static AttributeData? ContentAttributeOf(INamedTypeSymbol type) =>
        type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() is PageAttribute or EntryAttribute or ComponentAttribute or AssetAttribute);

    /// <summary>
    /// The one place that decides which types of a package assembly its rules look at: content types of any kind, types
    /// implementing IEntry or IComponent, their package bases, and the enums and plain objects reachable from their fields.
    /// Both the package's build and a site naming the package use it.
    /// </summary>
    internal static PackageScope PackageScopeOf(Compilation compilation, IAssemblySymbol assembly)
    {
        var aronia = AroniaAssemblies(compilation);
        var types = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var queue = new Queue<INamedTypeSymbol>();
        void Add(INamedTypeSymbol type)
        {
            var definition = type.OriginalDefinition;
            if (!SymbolEqualityComparer.Default.Equals(definition.ContainingAssembly, assembly))
            {
                return;
            }
            if (types.Add(definition))
            {
                queue.Enqueue(definition);
            }
        }
        var contentTypes = new List<INamedTypeSymbol>();
        foreach (var type in AllTypes(assembly.GlobalNamespace))
        {
            if (ContentAttributeOf(type) is not null)
            {
                contentTypes.Add(type);
                Add(type);
            }
            else if (Implements(type, "Aronia.IEntry") || Implements(type, "Aronia.IComponent"))
            {
                Add(type);
            }
        }
        while (queue.Count > 0)
        {
            var type = queue.Dequeue();
            for (var current = type.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            {
                if (aronia.Contains(current.ContainingAssembly))
                {
                    break;
                }
                if (SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, assembly))
                {
                    Add(current);
                }
                else
                {
                    break;
                }
            }
            if (type.TypeKind is TypeKind.Class or TypeKind.Struct)
            {
                foreach (var property in FieldProperties(type))
                {
                    foreach (var reachable in PackageReachableTypes(property.Type, assembly))
                    {
                        Add(reachable);
                    }
                }
                foreach (var property in type.GetMembers().OfType<IPropertySymbol>()
                    .Where(p => !p.IsStatic && HasOwnAttribute(p, "Aronia.ComputedAttribute")))
                {
                    foreach (var reachable in PackageReachableTypes(property.Type, assembly))
                    {
                        Add(reachable);
                    }
                }
            }
        }
        return new PackageScope(assembly, types,
            contentTypes.Where(t => types.Contains(t.OriginalDefinition)).OrderBy(t => MetadataName(t), StringComparer.Ordinal).ToList());
    }

    /// <summary>The package types a field's type can hold as a plain object or enum: through nullability, lists and other type arguments.</summary>
    private static IEnumerable<INamedTypeSymbol> PackageReachableTypes(ITypeSymbol type, IAssemblySymbol assembly)
    {
        if (type is not INamedTypeSymbol named)
        {
            yield break;
        }
        var definition = named.OriginalDefinition;
        if (SymbolEqualityComparer.Default.Equals(definition.ContainingAssembly, assembly))
        {
            if (definition.TypeKind == TypeKind.Enum)
            {
                yield return definition;
            }
            else if (definition.TypeKind == TypeKind.Class && ContentAttributeOf(definition) is null &&
                !Implements(definition, "Aronia.IEntry") && !Implements(definition, "Aronia.IComponent"))
            {
                yield return definition;
            }
        }
        foreach (var argument in named.TypeArguments)
        {
            foreach (var nested in PackageReachableTypes(argument, assembly))
            {
                yield return nested;
            }
        }
    }

    private static PackageScope ScopeOf(IAssemblySymbol assembly, Compilation compilation, Dictionary<string, PackageScope>? scopes)
    {
        if (scopes is not null && scopes.TryGetValue(assembly.Name, out var cached))
        {
            return cached;
        }
        var scope = PackageScopeOf(compilation, assembly);
        if (scopes is not null)
        {
            scopes[assembly.Name] = scope;
        }
        return scope;
    }

    private static void CheckPackageBaseChain(INamedTypeSymbol type, Compilation compilation, List<DiagnosticInfo> diagnostics,
        Dictionary<string, PackageScope>? packageScopes, Location? location)
    {
        for (var current = type.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            if (current.ContainingAssembly is not { } assembly || HasContentPackage(assembly) is false)
            {
                continue;
            }
            if (AroniaAssemblies(compilation).Contains(assembly))
            {
                break;
            }
            var scope = ScopeOf(assembly, compilation, packageScopes);
            if (!scope.Contains(current))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, location ?? type.Locations.FirstOrDefault(), current.Name, assembly.Name,
                    $"a site type ('{type.Name}') can't derive from it: it is outside the package's model scope (a package brings content types, types implementing IEntry or IComponent, their bases, and plain objects reachable from a content field)"));
                break;
            }
        }
    }

    private static void CheckPackageFieldRedeclarations(INamedTypeSymbol type, Compilation compilation, List<DiagnosticInfo> diagnostics, Location? location)
    {
        var aronia = AroniaAssemblies(compilation);
        var packageFields = new Dictionary<string, (INamedTypeSymbol Declaring, IPropertySymbol Property, IAssemblySymbol Assembly)>(StringComparer.Ordinal);
        for (var current = type.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            if (current.ContainingAssembly is not { } assembly || !HasContentPackage(assembly) || aronia.Contains(assembly))
            {
                continue;
            }
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>().Where(IsRedeclarableProperty))
            {
                if (!packageFields.ContainsKey(property.Name))
                {
                    packageFields[property.Name] = (current, property, assembly);
                }
            }
        }
        if (packageFields.Count == 0)
        {
            return;
        }
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            if (current.ContainingAssembly is { } assembly && (HasContentPackage(assembly) || aronia.Contains(assembly)))
            {
                break;
            }
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>().Where(IsRedeclarableProperty))
            {
                if (packageFields.TryGetValue(property.Name, out var packageField))
                {
                    if (HasAttribute(packageField.Property, "Aronia.ComputedAttribute") &&
                        (HasAttribute(property, "Aronia.ComputedAttribute") || property.OverriddenProperty is not null))
                    {
                        continue;
                    }
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, property.Locations.FirstOrDefault() ?? location,
                        $"{current.Name}.{property.Name}", packageField.Assembly.Name,
                        $"the field is redeclared from package base type '{packageField.Declaring.Name}'; package fields can't be overridden or hidden, rename or remove it"));
                }
            }
        }
    }

    private static bool IsRedeclarableProperty(IPropertySymbol property) =>
        !property.IsStatic && !property.IsIndexer && property.Name != "EqualityContract" &&
        property.ExplicitInterfaceImplementations.Length == 0;

    private static bool IsPropertyOutsidePackageScope(IPropertySymbol property, FieldContext context)
    {
        if (property.ContainingAssembly is not { } assembly || !HasContentPackage(assembly) ||
            AroniaAssemblies(context.Compilation).Contains(assembly))
        {
            return false;
        }
        var scope = ScopeOf(assembly, context.Compilation, context.PackageScopes);
        return !scope.Contains(property.ContainingType);
    }

    private static bool CheckFieldPackageTypes(ITypeSymbol type, string propertyName, Location? location, FieldContext context)
    {
        if (type is not INamedTypeSymbol named)
        {
            return true;
        }
        var definition = named.OriginalDefinition;
        if (definition.SpecialType == SpecialType.System_Nullable_T && named.TypeArguments.Length == 1)
        {
            return CheckFieldPackageTypes(named.TypeArguments[0], propertyName, location, context);
        }
        if (definition.ContainingAssembly is { } assembly && HasContentPackage(assembly) &&
            !AroniaAssemblies(context.Compilation).Contains(assembly))
        {
            if (definition.TypeKind == TypeKind.Struct)
            {
                context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, location, definition.Name, assembly.Name,
                    $"the field '{propertyName}' uses it, but structs aren't supported as package field types; use a class or record"));
                return false;
            }
            var scope = ScopeOf(assembly, context.Compilation, context.PackageScopes);
            if (!scope.Contains(definition))
            {
                context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, location, definition.Name, assembly.Name,
                    $"the field '{propertyName}' uses it, but it is outside the package's model scope (a package brings content types, types implementing IEntry or IComponent, their bases, and plain objects reachable from a content field)"));
                return false;
            }
        }
        foreach (var argument in named.TypeArguments)
        {
            if (!CheckFieldPackageTypes(argument, propertyName, location, context))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether a field is read from a package's compiled assembly: there is no initializer syntax in this compilation, so the
    /// value the site records is the package's canonical one (or its <c>[Default]</c>).
    /// </summary>
    private static bool UsesPackageMetadata(IPropertySymbol property, FieldContext context, PropertyDeclarationSyntax? syntax)
    {
        if (context.Package is { Metadata: true })
        {
            return true;
        }
        if (syntax is not null)
        {
            return false;
        }
        if (HasContentPackage(property.ContainingAssembly))
        {
            return true;
        }
        return context.Package is { Metadata: false } &&
            property.ContainingAssembly is { } assembly &&
            !string.Equals(assembly.Name, context.Package.AssemblyName, StringComparison.Ordinal);
    }

    private static void ReportPackage(List<DiagnosticInfo> diagnostics, Location? location, string type, PackageInfo package, string reason) =>
        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, location, type, package.AssemblyName, reason));

    private static DiagnosticInfo WrapPackageDiagnostic(DiagnosticInfo diagnostic, string type, string assembly)
    {
        if (diagnostic.Descriptor.Id == Diagnostics.ContentPackageError.Id || diagnostic.Descriptor.DefaultSeverity != DiagnosticSeverity.Error)
        {
            return diagnostic;
        }
        var original = diagnostic.ToDiagnostic().GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        return DiagnosticInfo.Create(Diagnostics.ContentPackageError, diagnostic.Location?.ToLocation(), type, assembly,
            $"{original} ({diagnostic.Descriptor.Id})");
    }

    /// <summary>
    /// Reads the content types of the package assemblies named by <c>[ContentModel(Include = typeof(…))]</c>. Only the
    /// named assemblies' own metadata is walked; an Include whose assembly has no <c>[assembly: ContentPackage]</c>, or
    /// isn't a public type, is ARN0043.
    /// </summary>
    public static PackageReadResult ReadIncludedPackages(IReadOnlyList<ContentInclude> includes, IReadOnlyList<ContentExclude> excludes,
        IReadOnlyList<ContentAllowed> allowedSites, IReadOnlyList<MetadataReference> references, List<DiagnosticInfo> diagnostics)
    {
        var compilation = CSharpCompilation.Create("Aronia.PackageReader", references: references);
        var types = new List<TypeModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var included = new HashSet<string>(StringComparer.Ordinal);
        var packages = new List<(ContentInclude Include, IAssemblySymbol Assembly, PackageInfo Package)>();
        foreach (var include in includes)
        {
            var location = include.Location?.ToLocation();
            var includedType = FindPackageType(compilation, include.MetadataName, include.AssemblyName);
            if (includedType is null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentModelInclude, location, include.TypeName,
                    $"the type wasn't found in assembly '{include.AssemblyName}'"));
                continue;
            }
            if (!IsPubliclyAccessible(includedType))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentModelInclude, location, include.TypeName,
                    $"it isn't public in assembly '{include.AssemblyName}' (its containing types must be public too); Include names any public type of the package's assembly"));
                continue;
            }
            var assembly = includedType.ContainingAssembly;
            var package = ReadPackage(assembly, metadata: true);
            if (package is null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentModelInclude, location, include.TypeName,
                    $"assembly '{assembly.Name}' has no [assembly: ContentPackage(\"…\")] attribute"));
                continue;
            }
            if (!IsValidPackagePrefix(package.Prefix))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidContentModelInclude, location, include.TypeName,
                    $"assembly '{assembly.Name}' declares the prefix '{package.Prefix}', which isn't a valid key (start with a lowercase letter, then letters and digits)"));
                continue;
            }
            if (seen.Add(assembly.Name))
            {
                included.Add(assembly.Name);
                packages.Add((include, assembly, package));
            }
        }

        var excludedKeys = new HashSet<(string Assembly, string Type)>();
        var excludedFullNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var exclude in excludes)
        {
            excludedKeys.Add((exclude.AssemblyName, exclude.MetadataName));
            excludedFullNames.Add(exclude.FullName);
        }

        var allowedMap = new Dictionary<(string Assembly, string Type), SortedSet<string>>();
        foreach (var allowed in allowedSites)
        {
            var key = (allowed.AssemblyName, allowed.MetadataName);
            if (!allowedMap.TryGetValue(key, out var siteIds))
            {
                allowedMap[key] = siteIds = new SortedSet<string>(StringComparer.Ordinal);
            }
            foreach (var site in allowed.Sites.Items)
            {
                siteIds.Add(site);
            }
        }

        foreach (var (_, assembly, _) in packages)
        {
            foreach (var type in AllTypes(assembly.GlobalNamespace))
            {
                var attributes = type.GetAttributes();
                if (attributes.Any(a => a.AttributeClass?.ToDisplayString() == SiteAttribute))
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, null, type.Name, assembly.Name,
                        "a package assembly can't declare a site: declare sites in the site's model assembly"));
                }
                if (attributes.Any(a => a.AttributeClass is { IsGenericType: true } c && c.OriginalDefinition.ToDisplayString().StartsWith("Aronia.AllowedInAttribute<", StringComparison.Ordinal)))
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, null, type.Name, assembly.Name,
                        "a package type can't declare [AllowedIn<T>]: the site's model limits a package's type with [AllowedIn(typeof(…), typeof(Site)…)] on its model class"));
                }
            }
        }

        foreach (var (_, assembly, package) in packages)
        {
            var scope = PackageScopeOf(compilation, assembly);
            var packageScopes = new Dictionary<string, PackageScope>(StringComparer.Ordinal) { [assembly.Name] = scope };
            foreach (var type in scope.ContentTypes.OrderBy(t => MetadataName(t), StringComparer.Ordinal))
            {
                var attribute = ContentAttributeOf(type);
                if (attribute is null)
                {
                    continue;
                }
                var key = (assembly.Name, MetadataName(type));
                if (excludedKeys.Contains(key))
                {
                    continue;
                }
                var parsed = ParseType(type, attribute, compilation, builtIn: false, package: package, allowedAssemblies: included,
                    packageScopes: packageScopes);
                if (allowedMap.TryGetValue(key, out var siteIds))
                {
                    parsed = parsed with { AllowedSites = siteIds.ToEquatableArray() };
                }
                types.Add(parsed);
            }
        }
        return new PackageReadResult(types.ToEquatableArray(), default,
            included.OrderBy(a => a, StringComparer.Ordinal).ToEquatableArray(),
            excludedFullNames.OrderBy(n => n, StringComparer.Ordinal).ToEquatableArray());
    }

    /// <summary>Finds a type by its metadata name in a named reference assembly, or anywhere in the metadata compilation's references.</summary>
    private static INamedTypeSymbol? FindPackageType(Compilation compilation, string metadataName, string assemblyName)
    {
        var fromAssembly = compilation.SourceModule.ReferencedAssemblySymbols
            .Where(a => a.Name == assemblyName)
            .Select(a => a.GetTypeByMetadataName(metadataName))
            .FirstOrDefault(t => t is not null);
        return fromAssembly ?? compilation.GetTypeByMetadataName(metadataName);
    }

    private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamespaceSymbol ns)
            {
                foreach (var nested in AllTypes(ns))
                {
                    yield return nested;
                }
            }
            else if (member is INamedTypeSymbol type)
            {
                yield return type;
                foreach (var nested in AllTypes(type))
                {
                    yield return nested;
                }
            }
        }
    }

    /// <summary>
    /// Checks the package's own build: the types in its model scope, judged by <see cref="PackageScopeOf"/> (the same
    /// function a site uses). Out-of-scope public types are not content types and build without a diagnostic. Returns
    /// only equatable diagnostics, never a symbol or a compilation.
    /// </summary>
    public static EquatableArray<DiagnosticInfo> CheckPackageAssembly(Compilation compilation)
    {
        var package = ReadPackage(compilation.Assembly, metadata: false);
        if (package is null)
        {
            return default;
        }
        var diagnostics = new List<DiagnosticInfo>();
        foreach (var group in compilation.Assembly.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == VisibilityGroupAttribute))
        {
            var groupName = group.ConstructorArguments.FirstOrDefault().Value as string ?? "";
            ReportPackage(diagnostics, group.ApplicationSyntaxReference?.GetSyntax().GetLocation(), $"[VisibilityGroup(\"{groupName}\")]", package,
                "a content package can't declare visibility groups: declare them in the site's model assembly");
        }
        foreach (var declaredType in AllTypes(compilation.Assembly.GlobalNamespace).OrderBy(MetadataName, StringComparer.Ordinal))
        {
            var attributes = declaredType.GetAttributes();
            if (attributes.Any(a => a.AttributeClass?.ToDisplayString() == SiteAttribute))
            {
                ReportPackage(diagnostics, declaredType.Locations.FirstOrDefault(), declaredType.Name, package,
                    "a package assembly can't declare a site: declare sites in the site's model assembly");
            }
            if (attributes.Any(a => a.AttributeClass is { IsGenericType: true } c && c.OriginalDefinition.ToDisplayString().StartsWith("Aronia.AllowedInAttribute<", StringComparison.Ordinal)))
            {
                ReportPackage(diagnostics, declaredType.Locations.FirstOrDefault(), declaredType.Name, package,
                    "a package type can't declare [AllowedIn<T>]: the site's model limits a package's type with [AllowedIn(typeof(…), typeof(Site)…)] on its model class");
            }
        }
        var contentModel = compilation.GetTypeByMetadataName("Aronia.IContentModel");
        foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace).OrderBy(MetadataName, StringComparer.Ordinal))
        {
            if (contentModel is not null && type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, contentModel)))
            {
                ReportPackage(diagnostics, type.Locations.FirstOrDefault(), type.Name, package,
                    "a package assembly can't declare a content model: declare the model in the site and name the package with [ContentModel(Include = typeof(…))]");
            }
        }
        var scope = PackageScopeOf(compilation, compilation.Assembly);
        var packageScopes = new Dictionary<string, PackageScope>(StringComparer.Ordinal) { [compilation.Assembly.Name] = scope };
        foreach (var type in scope.Types.OrderBy(MetadataName, StringComparer.Ordinal))
        {
            if (ContentAttributeOf(type) is not null)
            {
                // Attributed content types are parsed by the generator's syntax providers, which run their checks.
                continue;
            }
            var location = type.Locations.FirstOrDefault();
            if (type.TypeKind == TypeKind.Interface)
            {
                if (!IsPubliclyAccessible(type))
                {
                    ReportPackage(diagnostics, location, type.Name, package,
                        "the type isn't public (its containing types must be public too); the site's generated code uses it directly");
                }
                continue;
            }
            if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
            {
                continue;
            }
            CheckPackageMembers(type, compilation, package, diagnostics, location);
            CheckPackageShape(type, compilation, package, diagnostics, location);
            var fields = FieldProperties(type).ToList();
            if (fields.Count > 0)
            {
                var allowed = new HashSet<string>(StringComparer.Ordinal) { compilation.Assembly.Name };
                var objects = new Dictionary<string, ObjectModel>(StringComparer.Ordinal);
                var enums = new Dictionary<string, EnumModel>(StringComparer.Ordinal);
                var isEntry = Implements(type, "Aronia.IEntry") || Implements(type, "Aronia.IPage");
                var context = new FieldContext(compilation, diagnostics, objects, isEntry ? false : (bool?)null,
                    ImmutableStack<string>.Empty, InComponent: Implements(type, "Aronia.IComponent"), Enums: enums,
                    AllowedAssemblies: allowed, Package: package, DeclaringTypeName: type.Name, PackageScopes: packageScopes);
                foreach (var property in fields)
                {
                    ParseField(property, context);
                }
            }
        }
        return diagnostics.ToEquatableArray();
    }

    /// <summary>Whether a type and every type containing it are public (the site's generated code uses it directly).</summary>
    private static bool IsPubliclyAccessible(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The rules a package's own build enforces on its types (docs/spec/04-schema.md#content-types-from-packages):
    /// public types, members and constructors; no page types, starting content or computed values with a visibility;
    /// and stored fields whose defaults a new C# instance reliably has.
    /// </summary>
    private static void CheckPackageType(INamedTypeSymbol type, Compilation compilation, PackageInfo package, List<DiagnosticInfo> diagnostics, Location? location)
    {
        CheckPackageMembers(type, compilation, package, diagnostics, location);
        CheckPackageShape(type, compilation, package, diagnostics, location);
    }

    private static bool IsFieldProperty(IPropertySymbol property) =>
        !property.IsStatic && !property.IsIndexer && property.Name != "EqualityContract" &&
        property.ExplicitInterfaceImplementations.Length == 0 &&
        property.DeclaredAccessibility == Accessibility.Public &&
        property.GetMethod is not null && property.SetMethod is not null &&
        property.SetMethod.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal &&
        !HasAttribute(property, "Aronia.ComputedAttribute");

    private static bool HasAutoBackingField(IPropertySymbol property) =>
        property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .Any(f => f.Name == $"<{property.Name}>k__BackingField");

    private static bool HasCompilerGeneratedAccessor(IMethodSymbol method) =>
        method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");

    private static bool HasAutoAccessors(IPropertySymbol property) =>
        property.GetMethod is not null &&
        (HasAutoBackingField(property) ||
         (HasCompilerGeneratedAccessor(property.GetMethod) &&
          (property.SetMethod is null || HasCompilerGeneratedAccessor(property.SetMethod))));

    private static bool IsPartialProperty(IPropertySymbol property) =>
        property.PartialDefinitionPart is not null || property.PartialImplementationPart is not null ||
        property.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<PropertyDeclarationSyntax>()
            .Any(p => p.Modifiers.Any(m => m.ValueText == "partial"));

    private static bool IsAutoPropertySyntax(PropertyDeclarationSyntax syntax) =>
        syntax.ExpressionBody is null &&
        syntax.AccessorList is { Accessors.Count: > 0 } accessors &&
        accessors.Accessors.All(a => a.Body is null && a.ExpressionBody is null);

    private static bool IsAutoProperty(IPropertySymbol property, PackageInfo package)
    {
        if (property.IsAbstract || (!package.Metadata && IsPartialProperty(property)))
        {
            return false;
        }
        var syntax = package.Metadata
            ? null
            : property.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<PropertyDeclarationSyntax>().FirstOrDefault();
        return syntax is not null ? IsAutoPropertySyntax(syntax) : HasAutoAccessors(property);
    }

    /// <summary>A get-only helper (<c>Label =&gt; Name</c>) records nothing; a get-only auto-property looks like a stored field that is dropped.</summary>
    private static bool IsGetOnlyHelper(IPropertySymbol property, PackageInfo package) =>
        property.GetMethod is not null && property.SetMethod is null &&
        property.DeclaredAccessibility == Accessibility.Public &&
        !IsAutoProperty(property, package);

    private static void CheckPackageMembers(INamedTypeSymbol type, Compilation compilation, PackageInfo package, List<DiagnosticInfo> diagnostics, Location? location)
    {
        var aronia = AroniaAssemblies(compilation);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object && !aronia.Contains(current.ContainingAssembly); current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || property.IsIndexer || property.Name == "EqualityContract" || HasAttribute(property, "Aronia.ComputedAttribute"))
                {
                    continue;
                }
                if (property.ExplicitInterfaceImplementations.Length > 0)
                {
                    continue;
                }
                if (property.SetMethod is null &&
                    (property.GetMethod is null || property.DeclaredAccessibility != Accessibility.Public || IsGetOnlyHelper(property, package)))
                {
                    continue;
                }
                if (property.GetMethod is null || property.SetMethod is null ||
                    property.DeclaredAccessibility != Accessibility.Public ||
                    property.GetMethod.DeclaredAccessibility != Accessibility.Public ||
                    property.SetMethod.DeclaredAccessibility != Accessibility.Public)
                {
                    var getOnly = property.SetMethod is null && property.GetMethod is not null;
                    ReportPackage(diagnostics, property.Locations.FirstOrDefault() ?? location, $"{current.Name}.{property.Name}", package,
                        getOnly
                            ? "the property and its setter must be public: the site's generated code reads and sets it (a get-only auto-property looks like a stored field that is dropped; write a getter helper instead)"
                            : "the property and its setter must be public: the site's generated code reads and sets it");
                }
            }
        }
    }

    /// <summary>
    /// The shape of a package's stored fields and constructors: auto-properties declared in the package (not inherited
    /// from another assembly, redeclared or abstract), public types, and only the compiler-made parameterless constructor
    /// (a record's compiler-made copy constructor aside). The whole base chain is followed; computed values aren't stored
    /// fields and stay allowed.
    /// </summary>
    private static void CheckPackageShape(INamedTypeSymbol type, Compilation compilation, PackageInfo package, List<DiagnosticInfo> diagnostics, Location? location)
    {
        var aronia = AroniaAssemblies(compilation);
        var chain = new List<INamedTypeSymbol>();
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object && !aronia.Contains(current.ContainingAssembly); current = current.BaseType)
        {
            chain.Insert(0, current);
        }
        var earlier = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        foreach (var current in chain)
        {
            var inPackage = string.Equals(current.ContainingAssembly?.Name, package.AssemblyName, StringComparison.Ordinal);
            if (inPackage && !IsPubliclyAccessible(current))
            {
                ReportPackage(diagnostics, current.Locations.FirstOrDefault() ?? location, current.Name, package,
                    "the type isn't public (its containing types must be public too); the site's generated code uses it directly");
            }
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || property.IsIndexer || property.Name == "EqualityContract" || HasAttribute(property, "Aronia.ComputedAttribute") ||
                    property.ExplicitInterfaceImplementations.Length > 0)
                {
                    continue;
                }
                var isField = IsFieldProperty(property);
                if (!inPackage)
                {
                    if (isField)
                    {
                        ReportPackage(diagnostics, property.Locations.FirstOrDefault() ?? location, $"{type.Name}.{property.Name}", package,
                            $"the field is inherited from base type '{current.Name}' in another assembly ('{current.ContainingAssembly?.Name ?? "?"}'); declare the field once on '{type.Name}' in this package with an auto-property and initializer");
                        earlier[property.Name] = current;
                    }
                    continue;
                }
                if (earlier.TryGetValue(property.Name, out var declaredOn))
                {
                    ReportPackage(diagnostics, property.Locations.FirstOrDefault() ?? location, $"{current.Name}.{property.Name}", package,
                        $"the field is redeclared from base type '{declaredOn.Name}'; package fields can't be overridden or hidden, declare the field once with its initializer and [Default(…)] where needed");
                    continue;
                }
                if (isField)
                {
                    if (property.IsAbstract)
                    {
                        ReportPackage(diagnostics, property.Locations.FirstOrDefault() ?? location, $"{current.Name}.{property.Name}", package,
                            "an abstract property can't be stored as a field: give it a concrete getter and setter, or make it a get-only computed helper");
                    }
                    else if (!IsAutoProperty(property, package))
                    {
                        ReportPackage(diagnostics, property.Locations.FirstOrDefault() ?? location, $"{current.Name}.{property.Name}", package,
                            "a package field must be an auto-property with an initializer and no accessor body, backing field or partial declaration (write 'public bool On { get; init; } = false;', or mark it [Default(…)] instead)");
                    }
                    earlier[property.Name] = current;
                }
            }
        }
        if (package.Metadata)
        {
            return;
        }
        CheckPackageConstructors(type, compilation, package, diagnostics, location);
    }

    /// <summary>
    /// A checked package type and each of its bases from a package may have only the parameterless constructor the
    /// compiler makes. Every declared instance constructor and primary constructor is refused, whatever its
    /// accessibility, with a message that suggests an initializer or a static factory method. A record's compiler-made
    /// copy constructor is not such a declaration.
    /// </summary>
    private static void CheckPackageConstructors(INamedTypeSymbol type, Compilation compilation, PackageInfo package,
        List<DiagnosticInfo> diagnostics, Location? location)
    {
        var aronia = AroniaAssemblies(compilation);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object && !aronia.Contains(current.ContainingAssembly); current = current.BaseType)
        {
            if (!string.Equals(current.ContainingAssembly?.Name, package.AssemblyName, StringComparison.Ordinal))
            {
                continue;
            }
            var declared = current.InstanceConstructors.FirstOrDefault(constructor =>
                !(constructor.IsImplicitlyDeclared && constructor.Parameters.Length == 0) &&
                !(constructor.IsImplicitlyDeclared && current.IsRecord && constructor.Parameters.Length == 1 &&
                  SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, current)));
            if (declared is null)
            {
                continue;
            }
            var syntax = SyntaxIn<ConstructorDeclarationSyntax>(compilation, declared.DeclaringSyntaxReferences) as SyntaxNode ??
                SyntaxIn<TypeDeclarationSyntax>(compilation, declared.DeclaringSyntaxReferences);
            var where = syntax?.GetLocation() ?? declared.Locations.FirstOrDefault() ?? current.Locations.FirstOrDefault() ?? location;
            var fields = FieldProperties(current).Select(p => $"{current.Name}.{p.Name}").Distinct(StringComparer.Ordinal).ToList();
            var fieldNote = fields.Count == 0 ? "" : $" (stored fields: {string.Join(", ", fields)})";
            ReportPackage(diagnostics, where, current.Name, package,
                $"a package type may have only the parameterless constructor the compiler makes: remove its declared constructor or primary constructor and give each field its auto-property initializer or [Default(…)], or use a static factory method instead{fieldNote}");
        }
    }

    /// <summary>
    /// What a field parse needs: <see cref="TypeLocalized"/> is the declaring type's localization default, or null
    /// inside component and object types, where localization attributes don't apply.
    /// </summary>
    private sealed record FieldContext(
        Compilation Compilation,
        List<DiagnosticInfo> Diagnostics,
        Dictionary<string, ObjectModel> Objects,
        bool? TypeLocalized,
        ImmutableStack<string> ObjectPath,
        bool InComponent = false,
        Dictionary<string, EnumModel>? Enums = null,
        bool Computed = false,
        HashSet<string>? AllowedAssemblies = null,
        PackageInfo? Package = null,
        string? DeclaringTypeName = null,
        Dictionary<string, PackageScope>? PackageScopes = null);

    /// <summary>
    /// The localization of a field: whether it is in the variant, whether [Invariant] makes it an item field that is the
    /// same in every language of a matched list, and whether [Invariant] is on a standalone component type's field (whose
    /// own invariant part already means something else, so ModelResolver records the item meaning only where needed).
    /// </summary>
    private static (bool Localized, bool MatchedInvariant, bool InvariantDeclared) ReadLocalization(
        IPropertySymbol property, FieldContext context, Location? location, List<DiagnosticInfo> diagnostics)
    {
        var isLocalized = HasAttribute(property, "Aronia.LocalizedAttribute");
        var isInvariant = HasAttribute(property, "Aronia.InvariantAttribute");
        bool localized, matchedInvariant = false, invariantDeclared = false;
        if (context.TypeLocalized is not { } typeLocalized)
        {
            if (isLocalized && isInvariant)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.LocalizationMisuse, location, property.Name, "a field can't be both [Localized] and [Invariant]"));
            }
            else if (isLocalized)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.LocalizationMisuse, location, property.Name,
                    "fields of embedded component types and plain objects belong to the part of the field that holds them; localize that field instead"));
            }
            if (isInvariant && !isLocalized)
            {
                matchedInvariant = true;
            }
            localized = false;
        }
        else
        {
            if (isLocalized && isInvariant)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.LocalizationMisuse, location, property.Name, "a field can't be both [Localized] and [Invariant]"));
            }
            localized = isLocalized || (typeLocalized && !isInvariant);
            if (isInvariant && context.InComponent)
            {
                invariantDeclared = true;
            }
        }
        return (localized, matchedInvariant, invariantDeclared);
    }

    private static FieldModel? ParseField(IPropertySymbol property, FieldContext context)
    {
        var diagnostics = context.Diagnostics;
        var location = property.Locations.FirstOrDefault();
        if (IsPropertyOutsidePackageScope(property, context))
        {
            var assembly = property.ContainingAssembly!;
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, location,
                property.ContainingType.Name, assembly.Name,
                $"the field '{property.Name}' is declared on a type outside the package's model scope, so its default can't be read from metadata"));
            return null;
        }
        if (!CheckFieldPackageTypes(property.Type, property.Name, location, context))
        {
            return null;
        }
        var type = property.Type;
        var clrNullable = false;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableValue)
        {
            type = nullableValue.TypeArguments[0];
            clrNullable = true;
        }
        else if (type.IsReferenceType && property.NullableAnnotation == NullableAnnotation.Annotated)
        {
            clrNullable = true;
        }

        var fullName = CSharpNames.FullName(type).Replace("global::", "");
        var generic = type is INamedTypeSymbol { IsGenericType: true } named ? named.OriginalDefinition.ToDisplayString() : null;
        var typeArgument = type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } g ? g.TypeArguments[0] : null;
        var argumentName = typeArgument is null ? null : CSharpNames.FullName(typeArgument);

        var mapped = MapScalar(type);
        string? enumName = null;
        if (mapped is null && type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumType)
        {
            var enumModel = ParseEnum(enumType, location, context);
            if (enumModel is null)
            {
                return null;
            }
            enumName = enumModel.FullName;
            mapped = ("enum", null, "enum");
        }

        // A list of primitives: IReadOnlyList<T> with a scalar or enum item type.
        string? itemKind = null, itemFormat = null, itemAccessor = null, itemType = null;
        if (mapped is null && generic == "System.Collections.Generic.IReadOnlyList<T>" && typeArgument is not null)
        {
            var item = typeArgument;
            if (item is ITypeParameterSymbol)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedFieldType, location, property.Name, property.Type.ToDisplayString(),
                    "; a type parameter can't be a field's type; declare the field with a concrete type"));
                return null;
            }
            if (item is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } || item.NullableAnnotation == NullableAnnotation.Annotated)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedFieldType, location, property.Name, property.Type.ToDisplayString(),
                    "; list items can't be null"));
                return null;
            }
            var itemMapped = MapScalar(item);
            if (itemMapped is null && !context.Computed && IsPlainObject(item, context))
            {
                // A list of plain objects: each item gets a key (like a component) when saved.
                var itemObject = ParseObject((INamedTypeSymbol)item, location, context);
                if (itemObject is null)
                {
                    return null;
                }
                var listKey = CamelCase(property.Name);
                var (listLocalized, listMatchedInvariant, listInvariantDeclared) = ReadLocalization(property, context, location, diagnostics);
                int? listMax = EffectiveAttributes(property).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Aronia.MaxItemsAttribute")?.ConstructorArguments[0].Value as int?;
                if (clrNullable)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedFieldType, location, property.Name, property.Type.ToDisplayString(),
                        "; a list is never null: make it non-nullable with '= []'"));
                    return null;
                }
                var listDisplay = ReadDisplay(property, property.Name, diagnostics);
                foreach (var hint in EditorHints(property).Where(h => h is "MultiLine" or "Format"))
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, location, hint, property.Name, "it is a list of objects, and the hint is for text"));
                }
                var listEditor = new EditorModel(listDisplay?.Name, listDisplay?.Description, listDisplay?.Group, listDisplay?.Order,
                    HasAttribute(property, "Aronia.HiddenAttribute"), HasAttribute(property, "Aronia.ReadOnlyAttribute"), false, listDisplay?.Placeholder);
                CheckStega(property, "objects", null, location, diagnostics);
                // Expand/contract applies to a list of objects as to any field: [RenamedFrom] and [Retired].
                var listRenamedFrom = EffectiveAttributes(property)
                    .Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.RenamedFromAttribute" && a.ConstructorArguments.Length == 1 && a.ConstructorArguments[0].Value is string)
                    .Select(a => (string)a.ConstructorArguments[0].Value!)
                    .ToEquatableArray();
                var listRequired = property.IsRequired;
                var listDefault = ResolveFieldDefault(property, listRequired, clrNullable: false, "objects", "objects", null, null, context,
                    null, null, location, diagnostics);
                if (listDefault is null)
                {
                    return null;
                }
                var listModel = new FieldModel(
                    listKey, property.Name, "objects", null, "objects", listRequired, Nullable: false, ClrNullable: false,
                    listDefault, null, null, null, null, BuiltIn: false,
                    Localized: listLocalized,
                    Matched: HasAttribute(property, "Aronia.MatchedAttribute"),
                    MatchedInvariant: listMatchedInvariant,
                    InvariantDeclared: listInvariantDeclared,
                    ObjectName: itemObject.FullName,
                    MaxItems: listMax,
                    RenamedFrom: listRenamedFrom,
                    Retired: HasAttribute(property, "Aronia.RetiredAttribute"),
                    Location: LocationInfo.From(location),
                    ItemType: CSharpNames.FullName(item),
                    Editor: listEditor.IsEmpty ? null : listEditor);
                if (context.Package is { Metadata: false } listPackage)
                {
                    CheckPackageInitializer(property, listModel, context, listPackage, diagnostics);
                }
                return listModel;
            }
            if (itemMapped is null && item.TypeKind == TypeKind.Enum && item is INamedTypeSymbol itemEnum)
            {
                var enumModel = ParseEnum(itemEnum, location, context);
                if (enumModel is null)
                {
                    return null;
                }
                enumName = enumModel.FullName;
                itemMapped = ("enum", null, "enum");
            }
            if (itemMapped is { Kind: not ("richText" or "link" or "ref" or "refs" or "asset" or "component" or "components" or "json") } scalar)
            {
                (itemKind, itemFormat, itemAccessor) = scalar;
                itemType = CSharpNames.FullName(item);
                mapped = ("list", null, "list");
            }
            else
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedFieldType, location, property.Name, property.Type.ToDisplayString(),
                    "; a list holds primitives (string, numbers, bool, decimal, dates and times, enums, Slug, GeoPoint) or plain records; use Refs<T> or Components<T> for references and components"));
                return null;
            }
        }

        ObjectModel? objectModel = null;
        if (mapped is null && !context.Computed && IsPlainObject(type, context))
        {
            objectModel = ParseObject((INamedTypeSymbol)type, location, context);
            if (objectModel is null)
            {
                return null;
            }
            mapped = ("object", null, "object");
        }

        if (mapped is null)
        {
            var hint = type is ITypeParameterSymbol
                ? "; a type parameter can't be a field's type; declare the field with a concrete type"
                : fullName == "System.DateTime"
                    ? "; use DateTimeOffset for an instant or DateOnly for a date"
                    : "; supported: string, int, long, double, decimal, bool, DateOnly, TimeOnly, DateTimeOffset, enums, Slug, GeoPoint, JsonElement, RichText, RichText<T>, Link, Ref<T>, Refs<T>, Asset<T>, Component<T>, Components<T>, IReadOnlyList<T> of those primitives or of plain records, and plain records declared in the model";
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedFieldType, location, property.Name, property.Type.ToDisplayString(), hint));
            return null;
        }

        var (kind, format, accessor) = mapped.Value;
        if (kind == "json" && !context.Computed)
        {
            var packageName = context.Package?.AssemblyName;
            if (packageName is null && property.ContainingAssembly is { } propertyAssembly && HasContentPackage(propertyAssembly) &&
                !SymbolEqualityComparer.Default.Equals(propertyAssembly, context.Compilation.Assembly))
            {
                packageName = propertyAssembly.Name;
            }
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.JsonField, location, property.Name,
                packageName is null ? "" : $" in assembly '{packageName}'"));
        }
        var fieldDisplay = ReadDisplay(property, property.Name, diagnostics);
        if (context.Computed)
        {
            // [Display] (without Placeholder) and [Hidden] are what the admin shows of a computed value; the rest are for typing.
            if (fieldDisplay?.Placeholder is not null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, location, "Display", property.Name,
                    "a computed value is shown in the form, calculated and never typed; it takes no Placeholder"));
            }
            if (EditorHints(property).FirstOrDefault(h => h != "Hidden") is { } hint)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, location, hint, property.Name,
                    "a computed value is shown in the form, calculated and never typed (it is computed when the entry is published)"));
            }
            if (HasAttribute(property, "Aronia.StegaAttribute"))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.StegaMisuse, location, property.Name, "a computed value is never marked (the engine computes it)"));
            }
            // Rules of its own, as a field's (docs/spec/04-schema.md#computed-values-rules): what it is computed from gives it none.
            var computedVisibility = ReadFieldVisibility(property, nested: false, kind == "list" || clrNullable, location, diagnostics);
            var personal = EffectiveAttributes(property).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Aronia.PersonalDataAttribute");
            if (personal?.NamedArguments.Any(a => a.Key == "Placeholder") == true)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.PersonalDataUnscrubbable, location, property.Name,
                    "a computed value takes no placeholder (sync leaves it out, and it is computed again from the scrubbed fields)"));
            }
            if (kind is not ("text" or "number" or "boolean" or "date" or "time" or "instant" or "decimal" or "enum" or "slug" or "list"))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidComputed, location, property.Name,
                    "a computed value is a primitive (text, a number, bool, decimal, a date or time, an enum, a Slug) or a list of them"));
                return null;
            }
            foreach (var attribute in EffectiveAttributes(property))
            {
                var attributeClass = attribute.AttributeClass;
                var attributeName = attributeClass?.ToDisplayString();
                if (attributeName is "Aronia.SearchableAttribute" or "Aronia.FilterableAttribute" or "Aronia.SortableAttribute" or "Aronia.RetiredAttribute" or "Aronia.RenamedFromAttribute" or "Aronia.DefaultAttribute")
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidComputed, location, property.Name,
                        $"[{AttributeName(attributeClass!)}] doesn't apply to a computed value: it is never searched, filtered, sorted, retired or renamed"));
                }
                else if (attributeName is "Aronia.MaxLengthAttribute" or "Aronia.MinLengthAttribute" or "Aronia.PatternAttribute"
                    or "Aronia.UniqueAttribute" or "Aronia.MaxItemsAttribute" or "Aronia.RangeAttribute" or "Aronia.LocalizedAttribute" or "Aronia.InvariantAttribute"
                    or "Aronia.MatchedAttribute")
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidComputed, location, property.Name,
                        $"[{AttributeName(attributeClass!)}] doesn't apply to a computed value: it is never validated as input or given a locale; put the rule on the fields it is computed from"));
                }
                else if (attributeName == "Aronia.RichTextAttribute" || attributeClass is { IsGenericType: true } allowed
                    && allowed.OriginalDefinition.ToDisplayString().StartsWith("Aronia.AllowComponentsAttribute<", StringComparison.Ordinal))
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidComputed, location, property.Name,
                        $"[{AttributeName(attributeClass!)}] doesn't apply to a computed value: it is never rich text or a component field; put the rule on the fields it is computed from"));
                }
            }
            var computedEditor = new EditorModel(fieldDisplay?.Name, fieldDisplay?.Description, fieldDisplay?.Group, fieldDisplay?.Order,
                HasAttribute(property, "Aronia.HiddenAttribute"), ReadOnly: false, MultiLine: false);
            return new FieldModel(
                CamelCase(property.Name), property.Name, kind, format, accessor, Required: false, Nullable: clrNullable, ClrNullable: clrNullable,
                kind == "list" ? FieldDefault.EmptyList : FieldDefault.None, null, null, null, null, BuiltIn: false,
                EnumName: enumName, ItemKind: itemKind, ItemFormat: itemFormat, ItemAccessor: itemAccessor, ItemType: itemType,
                Location: LocationInfo.From(location),
                Permission: PermissionOf(property),
                PersonalData: personal is not null,
                Editor: computedEditor.IsEmpty ? null : computedEditor,
                Visibility: computedVisibility.ToEquatableArray());
        }
        var isList = kind is "refs" or "components" or "list";
        if (isList && clrNullable)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedFieldType, location, property.Name, property.Type.ToDisplayString(),
                "; a list is never null: make it non-nullable with '= []'"));
            return null;
        }

        var required = property.IsRequired;
        var nullable = clrNullable && !required;
        var enumModelForDefault = enumName is not null && context.Enums is { } enums && enums.TryGetValue(enumName, out var foundEnum) ? foundEnum : null;
        var fieldDefault = ResolveFieldDefault(property, required, clrNullable, kind, accessor, objectModel, enumModelForDefault,
            context, itemKind, itemAccessor, location, diagnostics);
        if (fieldDefault is null)
        {
            return null;
        }

        // Localization: the type's default, overridden per field. Inside component and object types the attributes
        // don't apply, because those fields belong to the part of the field that holds them; [Invariant] there is an
        // item field of a matched list (ModelResolver checks where that works).
        var (localized, matchedInvariant, invariantDeclared) = ReadLocalization(property, context, location, diagnostics);

        var targetSymbols = ImmutableArray<string>.Empty;
        if (kind is "ref" or "refs" or "asset" && argumentName is not null)
        {
            targetSymbols = [argumentName];
        }
        else if (kind is "component" or "components" or "richText")
        {
            var allowed = EffectiveAttributes(property)
                .Where(a => a.AttributeClass is { IsGenericType: true } c && c.OriginalDefinition.ToDisplayString().StartsWith("Aronia.AllowComponentsAttribute<", StringComparison.Ordinal))
                .SelectMany(a => a.AttributeClass!.TypeArguments)
                .Select(t => CSharpNames.FullName(t))
                .Distinct(StringComparer.Ordinal)
                .ToImmutableArray();
            // A plain RichText allows components only when [AllowComponents<…>] names them.
            targetSymbols = allowed.Length > 0 ? allowed : argumentName is null ? [] : [argumentName];
        }

        // Constraints on a list apply to its items, except [MaxItems].
        var valueKind = kind == "list" ? itemKind! : kind;
        var permission = PermissionOf(property);

        var allowedNodes = ImmutableArray<string>.Empty;
        var allowedMarks = ImmutableArray<string>.Empty;
        var allowDeclared = false;
        int? maxLength = null, minLength = null, maxItems = null;
        double? minimum = null, maximum = null;
        string? pattern = null;
        var unique = false;
        var renamedFrom = new List<string>();
        bool retired = false, filterable = false, sortable = false;
        string? searchable = null;
        var personalData = false;
        string? placeholder = null;
        foreach (var attribute in EffectiveAttributes(property))
        {
            switch (attribute.AttributeClass?.ToDisplayString())
            {
                case "Aronia.RenamedFromAttribute":
                    if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is string earlier)
                    {
                        renamedFrom.Add(earlier);
                    }
                    break;
                case "Aronia.RetiredAttribute":
                    retired = true;
                    break;
                case "Aronia.FilterableAttribute":
                case "Aronia.SortableAttribute":
                    var sorting = attribute.AttributeClass!.Name == "SortableAttribute";
                    var indexable = sorting
                        ? kind is "text" or "number" or "boolean" or "date" or "time" or "instant" or "slug" or "decimal" or "enum"
                        : kind is "text" or "number" or "boolean" or "date" or "time" or "instant" or "slug" or "decimal" or "enum" or "ref" or "refs" or "asset" or "list";
                    if (!indexable || context.ObjectPath.Any() || context.InComponent)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.NotIndexable, location, property.Name, sorting ? "Sortable" : "Filterable",
                            context.InComponent || context.ObjectPath.Any() ? $"a {kind} field inside a component or object has no index" : $"a {kind} field has no index"));
                    }
                    filterable |= !sorting;
                    sortable |= sorting;
                    break;
                case "Aronia.PersonalDataAttribute":
                    if (context.ObjectPath.Any() || context.InComponent)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.PersonalDataNested, location, property.Name));
                    }
                    personalData = true;
                    placeholder = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Placeholder").Value.Value as string;
                    break;
                case "Aronia.SearchableAttribute":
                    if (kind is not ("text" or "slug" or "richText"))
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.NotIndexable, location, property.Name, "Searchable", $"a {kind} field can't hold text to index"));
                    }
                    searchable = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int weight ? ((char)('A' + weight)).ToString() : "B";
                    break;
                case "Aronia.MaxLengthAttribute":
                    if (valueKind != "text")
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstraintKind, location, "MaxLength", property.Name, kind));
                    }
                    maxLength = attribute.ConstructorArguments[0].Value as int?;
                    break;
                case "Aronia.MinLengthAttribute":
                    if (valueKind != "text")
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstraintKind, location, "MinLength", property.Name, kind));
                    }
                    minLength = attribute.ConstructorArguments[0].Value as int?;
                    break;
                case "Aronia.RangeAttribute":
                    if (valueKind is not ("number" or "decimal"))
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstraintKind, location, "Range", property.Name, kind));
                    }
                    minimum = attribute.ConstructorArguments[0].Value as double?;
                    maximum = attribute.ConstructorArguments[1].Value as double?;
                    break;
                case "Aronia.MaxItemsAttribute":
                    if (!isList)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstraintKind, location, "MaxItems", property.Name, kind));
                    }
                    maxItems = attribute.ConstructorArguments[0].Value as int?;
                    break;
                case "Aronia.PatternAttribute":
                    if (valueKind != "text")
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstraintKind, location, "Pattern", property.Name, kind));
                    }
                    pattern = attribute.ConstructorArguments[0].Value as string;
                    if (pattern is not null && !IsValidPattern(pattern))
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstraintKind, location, "Pattern", property.Name, "text field with an invalid regular expression"));
                    }
                    break;
                case "Aronia.UniqueAttribute":
                    if (kind is not ("text" or "number" or "date" or "decimal" or "enum" or "slug") || context.ObjectPath.Any() || context.InComponent)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstraintKind, location, "Unique", property.Name,
                            context.InComponent || context.ObjectPath.Any() ? $"{kind} field inside a component or object" : kind));
                    }
                    unique = true;
                    break;
                case "Aronia.RichTextAttribute":
                    if (kind != "richText")
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstraintKind, location, "RichText", property.Name, kind));
                    }
                    var allow = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Allow").Value.Value is { } bits
                        ? Convert.ToInt64(bits, System.Globalization.CultureInfo.InvariantCulture)
                        : (1L << RichTextFeatureNames.Length) - 1;
                    allowedNodes = [.. RichTextFeatureNames.Where((_, i) => i < 9 && (allow & (1L << i)) != 0)];
                    allowedMarks = [.. RichTextFeatureNames.Where((_, i) => i >= 9 && (allow & (1L << i)) != 0)];
                    allowDeclared = true;
                    break;
            }
        }

        // Editor hints: [Format] on text (or each text of a list), [MultiLine] on text.
        string? textFormat = null;
        if (EffectiveAttributes(property).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Aronia.FormatAttribute") is { } formatAttribute)
        {
            var declared = formatAttribute.ConstructorArguments.Length == 1 ? formatAttribute.ConstructorArguments[0].Value as string : null;
            if (valueKind != "text")
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, location, "Format", property.Name, $"it is a {kind} field, and formats are for text"));
            }
            else if (declared is null || Array.IndexOf(TextFormats, declared) < 0)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, location, "Format", property.Name,
                    $"'{declared}' isn't a format Aronia knows ({string.Join(", ", TextFormats)}; Aronia.TextFormats)"));
            }
            else
            {
                textFormat = declared;
            }
        }
        var multiLine = HasAttribute(property, "Aronia.MultiLineAttribute");
        if (multiLine && kind != "text")
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, location, "MultiLine", property.Name, $"it is a {kind} field; a textarea is for text"));
        }
        var editor = new EditorModel(fieldDisplay?.Name, fieldDisplay?.Description, fieldDisplay?.Group, fieldDisplay?.Order,
            HasAttribute(property, "Aronia.HiddenAttribute"), HasAttribute(property, "Aronia.ReadOnlyAttribute"), multiLine, fieldDisplay?.Placeholder);
        var noStega = CheckStega(property, kind, itemKind, location, diagnostics);
        var visibility = ReadFieldVisibility(property, context.InComponent || context.ObjectPath.Any(), isList || clrNullable, location, diagnostics);

        if (personalData && ScrubProblem(kind, required, placeholder, minLength, maxLength, pattern, unique) is { } scrubProblem)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.PersonalDataUnscrubbable, location, property.Name, scrubProblem));
        }

        var key = CamelCase(property.Name);
        if (!KeyPattern.IsMatch(key))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidKey, location, key));
        }

        var fieldModel = new FieldModel(
            key, property.Name, kind, kind == "text" ? textFormat : format, accessor, required, nullable, clrNullable, fieldDefault,
            maxLength, minLength, minimum, maximum, BuiltIn: false,
            Localized: localized,
            Matched: HasAttribute(property, "Aronia.MatchedAttribute"),
            MatchedInvariant: matchedInvariant,
            InvariantDeclared: invariantDeclared,
            TypeArgument: argumentName,
            TargetSymbols: targetSymbols.ToEquatableArray(),
            ObjectName: objectModel?.FullName,
            MaxItems: maxItems,
            Pattern: pattern,
            Unique: unique,
            Location: LocationInfo.From(location),
            EnumName: enumName,
            ItemKind: itemKind,
            ItemFormat: kind == "list" && itemKind == "text" ? textFormat : itemFormat,
            ItemAccessor: itemAccessor,
            ItemType: itemType,
            Permission: permission,
            AllowedNodes: allowedNodes.ToEquatableArray(),
            AllowedMarks: allowedMarks.ToEquatableArray(),
            AllowDeclared: allowDeclared,
            RenamedFrom: renamedFrom.ToEquatableArray(),
            Retired: retired,
            Filterable: filterable,
            Sortable: sortable,
            Searchable: searchable,
            PersonalData: personalData,
            PersonalDataPlaceholder: placeholder,
            Editor: editor.IsEmpty ? null : editor,
            NoStega: noStega,
            Visibility: visibility.ToEquatableArray());
        if (context.Package is { Metadata: false } package)
        {
            CheckPackageInitializer(property, fieldModel, context, package, diagnostics);
        }
        return fieldModel;
    }

    /// <summary>The permission a field's or a computed value's <c>[RequiresPermission&lt;T&gt;]</c> names, or null.</summary>
    private static string? PermissionOf(IPropertySymbol property) => EffectiveAttributes(property).Select(a => a.AttributeClass)
        .LastOrDefault(a => a is { IsGenericType: true } && a.OriginalDefinition.ToDisplayString().StartsWith("Aronia.RequiresPermissionAttribute<", StringComparison.Ordinal))
        ?.TypeArguments[0].Name;

    /// <summary>
    /// A field's visibility (<c>[Visibility]</c> on the property, M20-B): who reads it on the Query API, as declared
    /// (sorted), or none. Only an entry type's own fields take one (a field rule inside a component or object would make
    /// every reader's document a different shape at depth), and its property must be nullable (a list reads empty), since
    /// a reader it doesn't admit gets the entry without it. Whether the names are declared groups, and that it isn't the
    /// title or a route pattern's field, is checked with the type (<see cref="CheckVisibility"/>).
    /// </summary>
    private static List<string> ReadFieldVisibility(IPropertySymbol property, bool nested, bool nullable, Location? location, List<DiagnosticInfo> diagnostics)
    {
        var attribute = EffectiveAttributes(property).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == VisibilityAttribute);
        if (attribute is null)
        {
            return [];
        }
        var names = attribute.ConstructorArguments.FirstOrDefault() is { Kind: TypedConstantKind.Array, IsNull: false } array
            ? array.Values.Select(v => v.Value as string).OfType<string>().Distinct().ToList()
            : [];
        string? problem = nested
            ? "[Visibility] goes on an entry type's own fields, not on a component's or a plain object's (they are read with the entry that holds them)"
            : names.Count == 0 || names.Contains("public")
                ? "a field's visibility names signedIn, nobody or visibility groups (public is every field's default, so leave the attribute out)"
                : names.Contains("nobody") && names.Count > 1
                    ? "nobody can't be combined with other names (it means no reader on the Query API)"
                    : names.Contains("signedIn") && names.Count > 1
                        ? "signedIn already admits every group; name it alone, or name the groups"
                        : !nullable
                            ? "a reader the field's visibility doesn't admit gets the entry without it, so its property must be nullable (string?, or required string? for a value publishing requires)"
                            : null;
        if (problem is not null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidVisibility, location, property.Name, problem));
            return [];
        }
        return names.OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// <c>[Stega(false)]</c> (docs/spec/07-frontend.md#stega): whether it turns marking off. Only text, rich text and lists
    /// of text are ever marked; on any other field the attribute is ARN0033.
    /// </summary>
    private static bool CheckStega(IPropertySymbol property, string kind, string? itemKind, Location? location, List<DiagnosticInfo> diagnostics)
    {
        var attribute = EffectiveAttributes(property).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Aronia.StegaAttribute");
        if (attribute is null)
        {
            return false;
        }
        if (kind is not ("text" or "richText") && !(kind == "list" && itemKind == "text"))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.StegaMisuse, location, property.Name,
                $"it is a {(kind == "list" ? $"list of {itemKind}" : kind)} field, and only text, rich text and lists of text carry marks"));
            return false;
        }
        return attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is false;
    }

    /// <summary>The length of the placeholder sync scrubs a required text field to without one: <c>scrubbed-</c> and 8 hex characters.</summary>
    private const int GeneratedPlaceholderLength = 17;

    /// <summary>
    /// Why sync's scrub couldn't give a [PersonalData] field a value that publishes (docs/spec/04-schema.md): null when it
    /// can. An optional field becomes null (or its default); a required text or slug field the declared placeholder (with
    /// <c>{hash}</c> as 8 hex characters) or <c>scrubbed-{8 hex}</c>, which must meet its constraints.
    /// </summary>
    private static string? ScrubProblem(string kind, bool required, string? placeholder, int? minLength, int? maxLength, string? pattern, bool unique)
    {
        var text = kind is "text" or "slug";
        if (placeholder is not null && !text)
        {
            return $"a placeholder replaces text, and this is a {kind} field (it is scrubbed to null when it is optional)";
        }
        if (placeholder is null)
        {
            if (!required)
            {
                return null;
            }
            if (!text)
            {
                return $"scrubbing has no value to put in a required {kind} field; make it optional (scrubbed to null)";
            }
            if (pattern is not null)
            {
                return "scrubbed-{8 hex} may not match its [Pattern]; declare a placeholder that does ([PersonalData(Placeholder = \"…\")])";
            }
            if (minLength > GeneratedPlaceholderLength || maxLength < GeneratedPlaceholderLength)
            {
                return $"scrubbed-{{8 hex}} ({GeneratedPlaceholderLength} characters) doesn't fit its length; declare a placeholder that does ([PersonalData(Placeholder = \"…\")])";
            }
            return null;
        }
        if (unique && placeholder.IndexOf("{hash}", StringComparison.Ordinal) < 0)
        {
            return "it is [Unique], so its placeholder needs {hash} (every scrubbed entry would get the same value)";
        }
        if (required && placeholder.Length == 0)
        {
            return "it is required, and an empty placeholder is no value (publishing refuses it)";
        }
        // {hash} is any 8 hex characters: all digits, all letters and mixed must each pass, measured as publishing measures
        // (text elements).
        foreach (var hash in HashSamples)
        {
            var sample = placeholder.Replace("{hash}", hash);
            var length = new System.Globalization.StringInfo(sample).LengthInTextElements;
            if (minLength is { } min && length < min || maxLength is { } max && length > max)
            {
                return $"the placeholder '{placeholder}' doesn't fit its length";
            }
            if (pattern is not null && IsValidPattern(pattern))
            {
                try
                {
                    if (!Content.PatternEnd.IsMatch(new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)), sample))
                    {
                        return $"the placeholder '{placeholder}' doesn't match its [Pattern] (with {{hash}} as {hash})";
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    // Left unchecked, for the other samples too: a build mustn't fail by how busy the machine is, and publishing checks the value.
                    pattern = null;
                }
            }
            if (kind == "slug" && !SlugRule.IsValid(sample))
            {
                return $"the placeholder '{placeholder}' isn't a slug ({SlugRule.Description})";
            }
        }
        return null;
    }

    /// <summary>Values {hash} may take that a placeholder is checked with: all digits, all letters, and mixed both ways.</summary>
    private static readonly string[] HashSamples = ["00000000", "99999999", "aaaaaaaa", "ffffffff", "0123abcd", "abcd0123"];

    /// <summary>The rich-text node and mark names in the order of <c>RichTextFeatures</c>' bits: nine nodes, then the marks.</summary>
    private static readonly string[] RichTextFeatureNames =
    [
        "paragraph", "heading", "bulletList", "orderedList", "blockquote", "codeBlock", "table", "horizontalRule", "hardBreak",
        "bold", "italic", "underline", "strike", "code", "subscript", "superscript", "link",
    ];

    private static bool IsValidPattern(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The kind, number format and serializer accessor of a type that maps to a field kind directly.</summary>
    internal static (string Kind, string? Format, string Accessor)? MapScalar(ITypeSymbol type)
    {
        var fullName = CSharpNames.FullName(type).Replace("global::", "");
        var generic = type is INamedTypeSymbol { IsGenericType: true } named ? named.OriginalDefinition.ToDisplayString() : null;
        return type.SpecialType switch
        {
            SpecialType.System_String => ("text", null, "string"),
            SpecialType.System_Int32 => ("number", "int32", "int32"),
            SpecialType.System_Int64 => ("number", "int64", "int64"),
            SpecialType.System_Double => ("number", "float64", "double"),
            SpecialType.System_Decimal => ("decimal", null, "decimal"),
            SpecialType.System_Boolean => ("boolean", null, "bool"),
            _ => (generic ?? fullName) switch
            {
                "System.DateOnly" => ("date", null, "date"),
                "System.TimeOnly" => ("time", null, "time"),
                "System.DateTimeOffset" => ("instant", null, "instant"),
                "Aronia.Slug" => ("slug", null, "slug"),
                "Aronia.GeoPoint" => ("geo", null, "geo"),
                "System.Text.Json.JsonElement" => ("json", null, "json"),
                "Aronia.RichText" => ("richText", null, "richText"),
                "Aronia.RichText<T>" => ("richText", null, "richText"),
                "Aronia.Link" => ("link", null, "link"),
                "Aronia.Ref<T>" => ("ref", null, "ref"),
                "Aronia.Refs<T>" => ("refs", null, "refs"),
                "Aronia.Asset<T>" => ("asset", null, "asset"),
                "Aronia.AssetBlob" => ("blob", null, "blob"),
                "Aronia.Component<T>" => ("component", null, "component"),
                "Aronia.Components<T>" => ("components", null, "components"),
                _ => null,
            },
        };
    }

    /// <summary>An enum type's members, keyed by their camelCase names, with their <c>[RenamedFrom]</c> history.</summary>
    private static EnumModel? ParseEnum(INamedTypeSymbol type, Location? usedAt, FieldContext context)
    {
        var fullName = CSharpNames.FullName(type);
        if (context.Enums is { } known && known.TryGetValue(fullName, out var existing))
        {
            return existing;
        }
        if (type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.FlagsAttribute"))
        {
            context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidEnum, usedAt, type.Name, "a [Flags] enum holds several values; use IReadOnlyList<TEnum> instead"));
            return null;
        }
        var members = type.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsConst && f.HasConstantValue).ToList();
        if (members.Count == 0)
        {
            context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidEnum, usedAt, type.Name, "it has no members"));
            return null;
        }
        var duplicate = members.GroupBy(m => EnumValue(m.ConstantValue)).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidEnum, usedAt, type.Name,
                $"{string.Join(" and ", duplicate.Select(m => m.Name))} have the same value; every member needs a value of its own"));
            return null;
        }
        var result = new List<EnumMemberModel>();
        foreach (var member in members)
        {
            var key = EnumMemberKey(member);
            if (!KeyPattern.IsMatch(key))
            {
                context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidKey, member.Locations.FirstOrDefault(), key));
            }
            var renamed = member.GetAttributes()
                .Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.RenamedFromAttribute" && a.ConstructorArguments.Length == 1)
                .Select(a => a.ConstructorArguments[0].Value as string ?? "")
                .ToList();
            var memberDisplay = ReadDisplay(member, $"{type.Name}.{member.Name}", context.Diagnostics);
            if (memberDisplay is { Description: not null } or { Group: not null } or { Order: not null } or { Placeholder: not null })
            {
                context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, memberDisplay.Location, "Display", $"{type.Name}.{member.Name}",
                    "an enum member takes only a Name (members keep their declared order)"));
            }
            result.Add(new EnumMemberModel(key, member.Name, renamed.ToEquatableArray(), memberDisplay?.Name, LocationInfo.From(member.Locations.FirstOrDefault())));
        }
        if (context.Package is { } package && !IsPubliclyAccessible(type))
        {
            ReportPackage(context.Diagnostics, usedAt, type.Name, package,
                "the enum type isn't public (its containing types must be public too); the site's generated code uses it directly");
        }
        var model = new EnumModel(type.Name, fullName, result.ToEquatableArray(), LocationInfo.From(type.Locations.FirstOrDefault()),
            context.Package is { Metadata: true } ? context.Package.AssemblyName : null);
        context.Enums?.Add(fullName, model);
        return model;
    }

    /// <summary>Whether a type may be read: source types of this compilation, or types of a named package assembly.</summary>
    private static bool IsReadable(ITypeSymbol type, FieldContext context) =>
        type.Locations.Any(l => l.IsInSource && l.SourceTree is { } tree && context.Compilation.SyntaxTrees.Contains(tree)) ||
        (context.AllowedAssemblies is not null && type.ContainingAssembly is { } assembly && context.AllowedAssemblies.Contains(assembly.Name)) ||
        HasContentPackage(type.ContainingAssembly);

    /// <summary>A plain record declared in the model: a class or record from source or a named package assembly that isn't a content or component type.</summary>
    private static bool IsPlainObject(ITypeSymbol type, FieldContext context) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsGenericType: false } named &&
        IsReadable(named, context) &&
        !named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is PageAttribute or EntryAttribute or ComponentAttribute or AssetAttribute) &&
        !Implements(named, "Aronia.IEntry") && !Implements(named, "Aronia.IComponent");

    private static ObjectModel? ParseObject(INamedTypeSymbol type, Location? usedAt, FieldContext context)
    {
        var fullName = CSharpNames.FullName(type);
        if (context.ObjectPath.Contains(fullName))
        {
            context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidObject, usedAt, type.Name, "it contains itself; plain objects can't be recursive"));
            return null;
        }
        if (context.Objects.TryGetValue(fullName, out var known))
        {
            return known;
        }
        if (type.GetMembers("StartingContent").FirstOrDefault(m => m.IsStatic) is { } starting)
        {
            context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent,
                starting.Locations.FirstOrDefault() ?? usedAt, type.Name,
                "a plain object has no entries; put StartingContent on the entry or page type that holds it"));
        }
        if (context.Package is null)
        {
            var objectLocation = usedAt ?? type.Locations.FirstOrDefault();
            CheckPackageBaseChain(type, context.Compilation, context.Diagnostics, context.PackageScopes, objectLocation);
            CheckPackageFieldRedeclarations(type, context.Compilation, context.Diagnostics, objectLocation);
        }

        var hasPublicParameterless = type.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public);
        var hasAccessibleParameterless = type.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);
        var constructible = !type.IsAbstract && !type.IsStatic && hasAccessibleParameterless;
        if (context.Package is { } package)
        {
            CheckPackageMembers(type, context.Compilation, package, context.Diagnostics, type.Locations.FirstOrDefault());
            CheckPackageShape(type, context.Compilation, package, context.Diagnostics, type.Locations.FirstOrDefault());
            if (type.IsAbstract || type.IsStatic || IsGenericTypeOrNestedInGeneric(type))
            {
                ReportPackage(context.Diagnostics, usedAt, type.Name, package,
                    "the plain object type must be a concrete, non-generic class the site's generated code can construct");
            }
            else if (package.Metadata && !hasPublicParameterless)
            {
                ReportPackage(context.Diagnostics, usedAt, type.Name, package,
                    "it needs the public parameterless constructor the compiler makes: remove its declared constructor or primary constructor and give each field its auto-property initializer or [Default(…)], or use a static factory method instead");
            }
        }
        if (!constructible)
        {
            if (context.Package is null)
            {
                context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidObject, usedAt, type.Name, "it needs an accessible parameterless constructor and init or set accessors on its fields"));
            }
            return null;
        }

        if (ReadDisplay(type, type.Name, context.Diagnostics) is { } objectDisplay)
        {
            context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.EditorAttributeMisuse, objectDisplay.Location, "Display", type.Name,
                "a plain object has no label of its own; label the fields that hold it, and its own fields"));
        }
        if (type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Aronia.WriteModeAttribute") is { } writeMode)
        {
            context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidWriteMode,
                writeMode.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? usedAt, type.Name,
                "it is a plain object; write mode lays out entry and page types"));
        }

        var inner = context with { TypeLocalized = null, ObjectPath = context.ObjectPath.Push(fullName), DeclaringTypeName = type.Name };
        var fields = new List<FieldModel>();
        foreach (var property in FieldProperties(type))
        {
            if (ParseField(property, inner) is { } field)
            {
                fields.Add(field);
            }
        }
        if (context.Package is null && IsInCompilation(type, context.Compilation))
        {
            CheckFieldDeclarations(type, context.Compilation, context.Diagnostics, usedAt ?? type.Locations.FirstOrDefault());
            if (ConstructorAssignmentChecker.HasConstructors(type, context.Compilation))
            {
                ConstructorAssignmentChecker.Check(type, context.Compilation, fields, context.Diagnostics);
            }
        }
        var packageAssembly = context.Package is { Metadata: true }
            ? context.Package.AssemblyName
            : type.ContainingAssembly is { } objectAssembly && HasContentPackage(objectAssembly) && !AroniaAssemblies(context.Compilation).Contains(objectAssembly)
                ? objectAssembly.Name
                : null;
        var model = new ObjectModel(type.Name, fullName, fields.ToEquatableArray(), LocationInfo.From(type.Locations.FirstOrDefault()), packageAssembly);
        context.Objects[fullName] = model;
        return model;
    }

    private enum RedeclaredGetterKind { Backing, Base, Other }

    /// <summary>A field's default, what went wrong, whether the value was really read (not a C# default standing in for an unreadable base), and whether ARN0012 should advise [Default].</summary>
    private readonly record struct DefaultLookup(FieldDefault? Value, string? Problem, bool Read, bool AdvisesDefaultAttribute = false)
    {
        public static DefaultLookup Found(FieldDefault? value, string? problem = null) => new(value, problem, value is not null);
        public static DefaultLookup Unread(FieldDefault? value, string? problem = null) => new(value, problem, false);
    }

    /// <summary>
    /// Reads a field's default from the most derived declaration. Its getter is classified first: its own backing field
    /// takes its initializer or the C# default, a getter returning only <c>base.X</c> takes the base declaration's
    /// default through every level, and any other getter takes only its own <c>[Default]</c>. A source-less declaration
    /// keeps its effective <c>[Default]</c>, else the C# default, and is never read; a base's default is read only when
    /// its source or <c>[Default]</c> makes it visible.
    /// </summary>
    private static DefaultLookup ResolveDefault(IPropertySymbol property, string accessor, ObjectModel? objectModel, EnumModel? enumModel,
        FieldContext context, string kind, string? itemKind, string? itemAccessor)
    {
        var part = property.PartialImplementationPart ?? property;
        var syntax = SyntaxIn<PropertyDeclarationSyntax>(context.Compilation, part.DeclaringSyntaxReferences);
        var initializer = InitializerOf(property, context.Compilation);
        var positional = syntax is null && IsPositionalParameterProperty(property, context.Compilation);
        var hasSource = syntax is not null || positional;
        var baseField = BaseFieldDeclaration(property);
        var ownDefaultAttribute = property.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == DefaultAttribute);
        var effectiveDefaultAttribute = EffectiveAttributes(property).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == DefaultAttribute);

        if (!hasSource)
        {
            if (effectiveDefaultAttribute is not null)
            {
                var fromAttribute = ResolveDefaultAttribute(property, effectiveDefaultAttribute, accessor, objectModel, enumModel, kind, itemKind, itemAccessor, out var attributeProblem);
                return fromAttribute is null ? DefaultLookup.Unread(null, attributeProblem) : DefaultLookup.Found(fromAttribute);
            }
            if (UsesPackageMetadata(property, context, syntax))
            {
                return DefaultLookup.Found(ResolveMetadataDefault(property, accessor, objectModel, enumModel));
            }
            if (syntax is null && accessor is "refs" or "components" or "list" or "objects")
            {
                // A built-in type read from metadata has no initializer to read; its lists start empty.
                return DefaultLookup.Unread(FieldDefault.EmptyList);
            }
            return DefaultLookup.Unread(CSharpFieldDefault(property, accessor, enumModel));
        }

        var getter = positional
            ? RedeclaredGetterKind.Backing
            : RedeclaredGetterKindOf(syntax!, property.Name);
        if (getter == RedeclaredGetterKind.Base && baseField is null)
        {
            getter = RedeclaredGetterKind.Other;
        }
        var cannotTakeDefault = HasNoConstantDefault(accessor, kind) || (ownDefaultAttribute is null && !TakesDefault(accessor, itemAccessor));
        switch (getter)
        {
            case RedeclaredGetterKind.Backing:
                if (effectiveDefaultAttribute is not null)
                {
                    var fromAttribute = ResolveDefaultAttribute(property, effectiveDefaultAttribute, accessor, objectModel, enumModel, kind, itemKind, itemAccessor, out var attributeProblem);
                    if (fromAttribute is null)
                    {
                        return DefaultLookup.Unread(null, attributeProblem);
                    }
                    CompareDefaultWithField(property, initializer, positional, fromAttribute, accessor, objectModel, enumModel, context, itemAccessor);
                    return DefaultLookup.Found(fromAttribute);
                }
                if (UsesPackageMetadata(property, context, syntax))
                {
                    return DefaultLookup.Found(ResolveMetadataDefault(property, accessor, objectModel, enumModel));
                }
                if (initializer is not null)
                {
                    return DefaultLookup.Found(EvaluateSourceInitializer(property, initializer, accessor, objectModel, enumModel, context, itemAccessor));
                }
                return DefaultLookup.Found(DefaultWithoutInitializer(property, positional, accessor, enumModel));

            case RedeclaredGetterKind.Base:
                // This property's initializer, if any, sets its own backing field, which its getter never reads.
                var baseLookup = ResolveDefault(baseField!, accessor, objectModel, enumModel, context, kind, itemKind, itemAccessor);
                if (ownDefaultAttribute is not null)
                {
                    var fromAttribute = ResolveDefaultAttribute(property, ownDefaultAttribute, accessor, objectModel, enumModel, kind, itemKind, itemAccessor, out var attributeProblem);
                    if (fromAttribute is null)
                    {
                        return DefaultLookup.Unread(null, attributeProblem);
                    }
                    if (baseLookup.Read && baseLookup.Value is not null && !baseLookup.Value.Equals(fromAttribute))
                    {
                        context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, property.Locations.FirstOrDefault(), property.Name,
                            "its [Default(…)] doesn't match the base field's default: change [Default] or the base field's default"));
                    }
                    return DefaultLookup.Found(fromAttribute);
                }
                // With what went wrong, if anything: a declaration between this one and the first must not be skipped.
                return baseLookup.Value is null && baseLookup.Problem is null && !cannotTakeDefault
                    ? baseLookup with { AdvisesDefaultAttribute = true }
                    : baseLookup;

            default:
                // For a kind that can't take [Default], asking for one is no help: keep the base's default.
                if (cannotTakeDefault)
                {
                    if (baseField is not null)
                    {
                        // The nearest base declaration that has one: a declaration in between may leave it out.
                        var fromBase = ResolveDefault(baseField, accessor, objectModel, enumModel, context, kind, itemKind, itemAccessor);
                        for (var next = BaseFieldDeclaration(baseField); fromBase.Value is null && next is not null; next = BaseFieldDeclaration(next))
                        {
                            fromBase = ResolveDefault(next, accessor, objectModel, enumModel, context, kind, itemKind, itemAccessor);
                        }
                        return fromBase;
                    }
                    if (ownDefaultAttribute is not null)
                    {
                        ResolveDefaultAttribute(property, ownDefaultAttribute, accessor, objectModel, enumModel, kind, itemKind, itemAccessor, out var attributeProblem);
                        return DefaultLookup.Unread(null, attributeProblem);
                    }
                    return DefaultLookup.Unread(initializer is not null
                        ? EvaluateSourceInitializer(property, initializer, accessor, objectModel, enumModel, context, itemAccessor)
                        : DefaultWithoutInitializer(property, positional, accessor, enumModel));
                }
                if (ownDefaultAttribute is not null)
                {
                    var fromAttribute = ResolveDefaultAttribute(property, ownDefaultAttribute, accessor, objectModel, enumModel, kind, itemKind, itemAccessor, out var attributeProblem);
                    return fromAttribute is null ? DefaultLookup.Unread(null, attributeProblem) : DefaultLookup.Found(fromAttribute);
                }
                return DefaultLookup.Unread(null,
                    "its getter doesn't only return its own backing field or the base field, so the default can't be read here: add [Default(…)] on this property");
        }
    }

    /// <summary>A field's default or the diagnostic that it has none, or null when the field can't keep its default.</summary>
    private static FieldDefault? ResolveFieldDefault(IPropertySymbol property, bool required, bool clrNullable, string kind, string accessor,
        ObjectModel? objectModel, EnumModel? enumModel, FieldContext context, string? itemKind, string? itemAccessor,
        Location? location, List<DiagnosticInfo> diagnostics)
    {
        var defaultAttribute = EffectiveAttributes(property).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == DefaultAttribute);
        if (defaultAttribute is not null && (required || clrNullable))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, location, property.Name,
                required ? "a required field has no default" : "a nullable field's default is null"));
        }
        if (required || clrNullable)
        {
            return FieldDefault.None;
        }
        var lookup = ResolveDefault(property, accessor, objectModel, enumModel, context, kind, itemKind, itemAccessor);
        var resolved = lookup.Value;
        var defaultProblem = lookup.Problem;
        if (resolved is not null)
        {
            return resolved;
        }
        if (defaultProblem is not null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, location, property.Name, defaultProblem));
        }
        else if (context.Package is { Metadata: false } failedPackage &&
            SyntaxIn<PropertyDeclarationSyntax>(context.Compilation, property.DeclaringSyntaxReferences)?.Initializer?.Value is not null)
        {
            var owner = $"{property.ContainingType.Name}.{property.Name}";
            var reason = kind == "objects"
                ? "a list of plain objects starts empty: write '= []'"
                : kind is "list" or "refs" or "components"
                    ? "a list's initializer must be a collection expression of constants: write '= []', or the values [Default] names"
                    : kind == "object"
                        ? "a plain object starts with '= new()' or '= new X()' of its own type, with no arguments or object or collection initializer"
                        : kind == "richText"
                            ? "rich text has no constant initializer: make the field required or nullable"
                            : "its initializer must be a constant of the field's own type, or you can choose the value with [Default(…)] instead of an expression the compiler doesn't fold; if the value is null, make the field nullable or required";
            ReportPackage(diagnostics, location, owner, failedPackage, reason);
        }
        else if (context.Package is { } enumPackage && kind == "enum")
        {
            var owner = $"{property.ContainingType.Name}.{property.Name}";
            ReportPackage(diagnostics, location, owner, enumPackage,
                "the enum has no member with value 0 and the field has no [Default]: make it required or nullable, or mark it [Default(…)]");
        }
        else if (context.Package is { } missingDefaultPackage)
        {
            var owner = $"{property.ContainingType.Name}.{property.Name}";
            ReportPackage(diagnostics, location, owner, missingDefaultPackage,
                kind is "list" or "refs" or "components" or "objects"
                    ? "a list field needs an initializer: a new C# instance has null, while the site records [] (write '= []')"
                    : "its default is missing: a new C# instance has no value the site can record here; write an initializer matching what the site records, or make it nullable or required");
        }
        else
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.NoDefault, location, property.Name,
                kind == "objects"
                    ? "mark it 'required', or give it '= []'"
                    : lookup.AdvisesDefaultAttribute
                        ? "mark it 'required', make it nullable, or add [Default(…)] on this property"
                        : "mark it 'required', make it nullable, or give it a constant initializer"));
        }
        return null;
    }

    /// <summary>A property's initializer. A partial property can have it on either part.</summary>
    internal static ExpressionSyntax? InitializerOf(IPropertySymbol property, Compilation compilation)
    {
        foreach (var part in new[] { property, property.PartialImplementationPart, property.PartialDefinitionPart })
        {
            if (part is not null &&
                SyntaxIn<PropertyDeclarationSyntax>(compilation, part.DeclaringSyntaxReferences)?.Initializer?.Value is { } initializer)
            {
                return initializer;
            }
        }
        return null;
    }

    private static bool IsPositionalParameterProperty(IPropertySymbol property, Compilation compilation)
    {
        foreach (var reference in property.DeclaringSyntaxReferences)
        {
            var node = reference.GetSyntax();
            if (node is ParameterSyntax && compilation.SyntaxTrees.Contains(node.SyntaxTree))
            {
                return true;
            }
        }
        if (property.ContainingType is { IsRecord: true } type)
        {
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                var node = reference.GetSyntax();
                if (node is RecordDeclarationSyntax { ParameterList: { } parameters } && compilation.SyntaxTrees.Contains(node.SyntaxTree) &&
                    parameters.Parameters.Any(p => p.Identifier.ValueText == property.Name))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static void CompareDefaultWithField(IPropertySymbol property, ExpressionSyntax? initializer, bool positional, FieldDefault fromAttribute,
        string accessor, ObjectModel? objectModel, EnumModel? enumModel, FieldContext context, string? itemAccessor)
    {
        if (context.Package is not null || property.ContainingAssembly is not { } ownAssembly ||
            !SymbolEqualityComparer.Default.Equals(ownAssembly, context.Compilation.Assembly))
        {
            return;
        }
        if (positional)
        {
            context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, property.Locations.FirstOrDefault(), property.Name,
                "a positional parameter has no place for an initializer: write the field as an ordinary property with an initializer matching [Default(…)]"));
            return;
        }
        if (initializer is not null)
        {
            var actual = EvaluateSourceInitializer(property, initializer, accessor, objectModel, enumModel, context, itemAccessor);
            if (actual is not null && !actual.Equals(fromAttribute))
            {
                context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, property.Locations.FirstOrDefault(), property.Name,
                    "its initializer doesn't match [Default(…)]: write the initializer to match [Default(…)] or change [Default]"));
            }
        }
        else
        {
            var csharpDefault = CSharpDefaultValue(property.Type, accessor, clrNullable: false, enumModel, out var csharpProblem);
            if (csharpDefault is null || !csharpDefault.Equals(fromAttribute))
            {
                var reason = csharpProblem is null
                    ? "its [Default(…)] doesn't match what a new C# instance has without an initializer: add an initializer or change [Default]"
                    : $"{csharpProblem}; its [Default(…)] doesn't match what a new C# instance has without an initializer, so add an initializer or change [Default]";
                context.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, property.Locations.FirstOrDefault(), property.Name, reason));
            }
        }
    }

    private static FieldDefault? ResolveMetadataDefault(IPropertySymbol property, string accessor, ObjectModel? objectModel, EnumModel? enumModel) =>
        accessor switch
        {
            "refs" or "components" or "list" or "objects" => FieldDefault.EmptyList,
            "string" or "slug" => new FieldDefault("string", ""),
            "bool" => new FieldDefault("bool", "false"),
            "int32" or "int64" or "double" => new FieldDefault("number", "0"),
            "decimal" => new FieldDefault("decimal", "0"),
            "enum" => EnumDefault(property.Type, enumModel, 0m),
            "richText" => FieldDefault.EmptyRichText,
            "object" => objectModel is not null && objectModel.Fields.All(f => !f.Required) ? FieldDefault.Object(objectModel.FullName) : null,
            _ => null,
        };

    /// <summary>The default of a field without an initializer. A positional list has no place for one, so it starts empty.</summary>
    private static FieldDefault? DefaultWithoutInitializer(IPropertySymbol property, bool positional, string accessor, EnumModel? enumModel) =>
        positional && accessor is ("refs" or "components" or "list" or "objects")
            ? FieldDefault.EmptyList
            : CSharpFieldDefault(property, accessor, enumModel);

    private static FieldDefault? CSharpFieldDefault(IPropertySymbol property, string accessor, EnumModel? enumModel) =>
        accessor switch
        {
            "int32" or "int64" or "double" => new FieldDefault("number", "0"),
            "decimal" => new FieldDefault("decimal", "0"),
            "bool" => new FieldDefault("bool", "false"),
            "slug" => new FieldDefault("string", ""),
            // default(TEnum) is the member with the value 0.
            "enum" => EnumDefault(property.Type, enumModel, 0m),
            _ => null,
        };

    /// <summary>The base declaration whose field a derived field overrides or redeclares, or null when there is none.</summary>
    internal static IPropertySymbol? BaseFieldDeclaration(IPropertySymbol property)
    {
        for (var current = property.ContainingType?.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var candidate in current.GetMembers(property.Name).OfType<IPropertySymbol>())
            {
                if (IsFieldProperty(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    /// <summary>What a property's getter reads: its own backing field (`get;` or `field`), only <c>base.X</c>, or something else.</summary>
    private static RedeclaredGetterKind RedeclaredGetterKindOf(PropertyDeclarationSyntax syntax, string propertyName)
    {
        var getter = syntax.AccessorList?.Accessors.FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword));
        if (getter is null)
        {
            return RedeclaredGetterKind.Other;
        }
        if (getter.Body is null && getter.ExpressionBody is null)
        {
            return RedeclaredGetterKind.Backing;
        }
        var returned = getter.ExpressionBody?.Expression as ExpressionSyntax;
        if (returned is null && getter.Body is { Statements.Count: 1 } body &&
            body.Statements[0] is ReturnStatementSyntax { Expression: { } returnedExpression })
        {
            returned = returnedExpression;
        }
        while (returned is ParenthesizedExpressionSyntax parenthesized)
        {
            returned = parenthesized.Expression;
        }
        if (returned is FieldExpressionSyntax or IdentifierNameSyntax { Identifier.ValueText: "field" })
        {
            return RedeclaredGetterKind.Backing;
        }
        if (returned is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax, Name.Identifier.ValueText: var name } &&
            name == propertyName)
        {
            return RedeclaredGetterKind.Base;
        }
        return RedeclaredGetterKind.Other;
    }

    /// <summary>Evaluates a source initializer a site's own type writes, or null when it isn't a simple constant the manifest can record.</summary>
    private static FieldDefault? EvaluateSourceInitializer(IPropertySymbol property, ExpressionSyntax initializer, string accessor,
        ObjectModel? objectModel, EnumModel? enumModel, FieldContext context, string? itemAccessor)
    {
        if (accessor is "refs" or "components" or "list" or "objects")
        {
            if (accessor is "refs" or "components")
            {
                return initializer is CollectionExpressionSyntax { Elements.Count: 0 } ? FieldDefault.EmptyList : null;
            }
            if (accessor == "objects")
            {
                var empty = initializer switch
                {
                    CollectionExpressionSyntax { Elements.Count: 0 } => true,
                    ArrayCreationExpressionSyntax { Initializer: { Expressions.Count: 0 } } => true,
                    ImplicitArrayCreationExpressionSyntax { Initializer: { Expressions.Count: 0 } } => true,
                    _ => false,
                };
                return empty ? FieldDefault.EmptyList : null;
            }
            var modelForList = SemanticModelOf(context.Compilation, initializer);
            if (modelForList is null)
            {
                return null;
            }
            List<ExpressionSyntax?>? elements = initializer switch
            {
                CollectionExpressionSyntax collection => collection.Elements
                    .Select(element => element is ExpressionElementSyntax expression ? expression.Expression : null).ToList(),
                ArrayCreationExpressionSyntax { Initializer: { } array } => array.Expressions.Select(expression => (ExpressionSyntax?)expression).ToList(),
                ImplicitArrayCreationExpressionSyntax { Initializer: { } array } => array.Expressions.Select(expression => (ExpressionSyntax?)expression).ToList(),
                _ => null,
            };
            if (elements is null)
            {
                return null;
            }
            var items = new List<FieldDefault>();
            foreach (var element in elements)
            {
                if (element is null)
                {
                    return null;
                }
                var itemConstant = modelForList.GetConstantValue(element);
                if (!itemConstant.HasValue || itemConstant.Value is null)
                {
                    return null;
                }
                var item = DefaultFromValue(itemAccessor ?? "", itemConstant.Value, property.Type, enumModel, fromList: true, out _);
                if (item is null)
                {
                    return null;
                }
                items.Add(item);
            }
            return FieldDefault.List(items.ToEquatableArray());
        }
        if (accessor == "object")
        {
            var isNew = initializer switch
            {
                ImplicitObjectCreationExpressionSyntax { Initializer: null, ArgumentList.Arguments.Count: 0 } => true,
                ObjectCreationExpressionSyntax { Initializer: null } creation => creation.ArgumentList is null || creation.ArgumentList.Arguments.Count == 0,
                _ => false,
            };
            // Every field of the object needs a default of its own for 'new()' to be a recordable default.
            return isNew && objectModel is not null && objectModel.Fields.All(f => !f.Required) ? FieldDefault.Object(objectModel.FullName) : null;
        }

        var model = SemanticModelOf(context.Compilation, initializer);
        if (model is null)
        {
            return null;
        }
        var constant = model.GetConstantValue(initializer);
        if (constant.HasValue)
        {
            switch (accessor)
            {
                case "string" when constant.Value is string s:
                    return new FieldDefault("string", s);
                case "bool" when constant.Value is bool b:
                    return new FieldDefault("bool", b ? "true" : "false");
                case "int32" or "int64" when constant.Value is int or long or short or byte:
                    return new FieldDefault("number", Convert.ToInt64(constant.Value, System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture));
                case "decimal" when constant.Value is decimal or int or long:
                    return new FieldDefault("decimal", FormatDecimal(Convert.ToDecimal(constant.Value, System.Globalization.CultureInfo.InvariantCulture)));
                case "slug" when constant.Value is string slug:
                    return new FieldDefault("string", slug);
                case "enum" when constant.Value is not null:
                    return EnumDefault(property.Type, enumModel, EnumValue(constant.Value));
                case "double" when constant.Value is int or long or double or float:
                    var d = Convert.ToDouble(constant.Value, System.Globalization.CultureInfo.InvariantCulture);
                    if (double.IsNaN(d) || double.IsInfinity(d))
                    {
                        return null;
                    }
                    return new FieldDefault("number", d.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
            return null;
        }

        var symbol = model.GetSymbolInfo(initializer).Symbol;
        var name = symbol?.ToDisplayString();
        return (accessor, name) switch
        {
            ("richText", "Aronia.RichText.Empty") => FieldDefault.EmptyRichText,
            ("richText", { } generic) when generic.StartsWith("Aronia.RichText<", StringComparison.Ordinal) && generic.EndsWith(">.Empty", StringComparison.Ordinal) => FieldDefault.EmptyRichText,
            ("string", "string.Empty") => new FieldDefault("string", ""),
            _ => null,
        };
    }

    /// <summary>Whether <c>[Default(…)]</c> can name a value for the field: the kinds <see cref="DefaultFromValue"/> reads, and lists of them.</summary>
    private static bool TakesDefault(string accessor, string? itemAccessor) =>
        (accessor == "list" ? itemAccessor : accessor) is "string" or "slug" or "bool" or "int32" or "int64" or "double" or "decimal" or "enum";

    private static bool HasNoConstantDefault(string accessor, string kind) =>
        accessor == "object" || kind is "object" or "objects" ||
        accessor is "refs" or "components" or "ref" or "component" or "richText";

    /// <summary>Reads a <c>[Default(…)]</c>: a scalar constant, or several values or an array for a list field.</summary>
    private static FieldDefault? ResolveDefaultAttribute(IPropertySymbol property, AttributeData attribute, string accessor, ObjectModel? objectModel,
        EnumModel? enumModel, string kind, string? itemKind, string? itemAccessor, out string? problem)
    {
        problem = null;
        if (kind == "objects" || accessor == "objects")
        {
            problem = "a list of plain objects starts empty: write '= []'";
            return null;
        }
        if (HasNoConstantDefault(accessor, kind))
        {
            problem = "this field has no constant default to give; plain objects start from their own fields' defaults, and rich text from RichText.Empty";
            return null;
        }
        if (attribute.ConstructorArguments.Length != 1)
        {
            problem = "it needs one value";
            return null;
        }
        var argument = attribute.ConstructorArguments[0];
        if (argument.IsNull)
        {
            problem = "null isn't a default the manifest can record";
            return null;
        }
        if (accessor == "list")
        {
            var items = new List<FieldDefault>();
            if (argument.Kind == TypedConstantKind.Array || argument.Type is IArrayTypeSymbol)
            {
                foreach (var element in argument.Values)
                {
                    if (DefaultFromConstant(element, itemAccessor ?? "", property.Type, enumModel, fromList: true, out var itemProblem) is not { } item)
                    {
                        problem = itemProblem ?? "one of its items has no default the manifest can record";
                        return null;
                    }
                    items.Add(item);
                }
            }
            else if (!argument.IsNull)
            {
                if (DefaultFromConstant(argument, itemAccessor ?? "", property.Type, enumModel, fromList: true, out var itemProblem) is not { } item)
                {
                    problem = itemProblem ?? "its value has no default the manifest can record";
                    return null;
                }
                items.Add(item);
            }
            return FieldDefault.List(items.ToEquatableArray());
        }
        if (argument.Kind == TypedConstantKind.Array || argument.Type is IArrayTypeSymbol)
        {
            problem = "a list value is for a list field";
            return null;
        }
        return DefaultFromConstant(argument, accessor, property.Type, enumModel, fromList: false, out problem);
    }

    private static FieldDefault? DefaultFromConstant(TypedConstant constant, string accessor, ITypeSymbol fieldType, EnumModel? enumModel, bool fromList, out string? problem)
    {
        problem = null;
        if (constant.IsNull)
        {
            problem = "null isn't a default the manifest can record";
            return null;
        }
        if (accessor == "enum")
        {
            var enumType = EnumTypeOf(fieldType, fromList);
            if (enumType is not null && (constant.Kind != TypedConstantKind.Enum || constant.Type is null || !SymbolEqualityComparer.Default.Equals(constant.Type, enumType)))
            {
                problem = $"an enum field wants a member of {enumType.Name}";
                return null;
            }
        }
        return DefaultFromValue(accessor, constant.Value, fieldType, enumModel, fromList, out problem);
    }

    private static FieldDefault? DefaultFromValue(string accessor, object? value, ITypeSymbol fieldType, EnumModel? enumModel, bool fromList, out string? problem)
    {
        problem = null;
        switch (accessor)
        {
            case "string" or "slug":
                if (value is string text)
                {
                    return new FieldDefault("string", text);
                }
                problem = "a text field wants text";
                return null;
            case "bool":
                if (value is bool flag)
                {
                    return new FieldDefault("bool", flag ? "true" : "false");
                }
                problem = "a boolean field wants true or false";
                return null;
            case "int32":
                if (!TryInteger(value, out var intValue))
                {
                    problem = "a number field wants a whole number";
                    return null;
                }
                if (intValue < int.MinValue || intValue > int.MaxValue)
                {
                    problem = "the value doesn't fit an int";
                    return null;
                }
                return new FieldDefault("number", intValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
            case "int64":
                if (!TryInteger(value, out var longValue))
                {
                    problem = "a number field wants a whole number";
                    return null;
                }
                return new FieldDefault("number", longValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
            case "double":
                if (!TryDouble(value, out var doubleValue) || double.IsNaN(doubleValue) || double.IsInfinity(doubleValue))
                {
                    problem = "a number field wants a finite number";
                    return null;
                }
                return new FieldDefault("number", doubleValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            case "decimal":
                decimal decimalValue;
                if (value is string decimalText)
                {
                    if (!decimal.TryParse(decimalText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimalValue))
                    {
                        problem = "a decimal field wants a number such as \"1.5\"";
                        return null;
                    }
                }
                else if (!TryDecimal(value, out decimalValue))
                {
                    problem = "a decimal field wants a number";
                    return null;
                }
                return new FieldDefault("decimal", FormatDecimal(decimalValue));
            case "enum":
                var enumType = EnumTypeOf(fieldType, fromList);
                if (enumType is null)
                {
                    problem = "the enum type wasn't found";
                    return null;
                }
                var members = enumType.GetMembers().OfType<IFieldSymbol>().Where(m => m.IsConst && m.HasConstantValue).ToList();
                var numeric = EnumValue(value);
                var member = members.FirstOrDefault(m => EnumValue(m.ConstantValue) == numeric);
                if (member is null)
                {
                    problem = $"no member of {enumType.Name} has that value";
                    return null;
                }
                return new FieldDefault("enum", EnumMemberKey(member));
            default:
                problem = "this field kind has no [Default]";
                return null;
        }
    }

    private static ITypeSymbol? EnumTypeOf(ITypeSymbol type, bool fromList)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }
        if (fromList && type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } list)
        {
            type = list.TypeArguments[0];
        }
        return type.TypeKind == TypeKind.Enum ? type : null;
    }

    private static bool TryInteger(object? value, out long result)
    {
        switch (value)
        {
            case sbyte or byte or short or ushort or int or uint or long:
                result = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
                return true;
            case ulong u when u <= long.MaxValue:
                result = (long)u;
                return true;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d) && Math.Truncate(d) == d && d >= long.MinValue && d <= long.MaxValue:
                result = (long)d;
                return true;
            case decimal m when Math.Truncate(m) == m && m >= long.MinValue && m <= long.MaxValue:
                result = (long)m;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryDouble(object? value, out double result)
    {
        switch (value)
        {
            case sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal:
                result = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
                return true;
            default:
                result = 0;
                return false;
        }
    }

    internal static bool TryDecimal(object? value, out decimal result)
    {
        switch (value)
        {
            case sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal:
                try
                {
                    result = Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                }
                catch (OverflowException)
                {
                    break;
                }
            default:
                break;
        }
        result = 0;
        return false;
    }

    /// <summary>
    /// A package's stored fields must start with the value the site records from metadata. The build accepts only the short
    /// list of forms that can express that value: a constant of the field's own type as the compiler folds it, null or
    /// default, an empty collection expression or a collection of constants that <c>[Default]</c> names, or new()/new X()
    /// of the field's exact plain-object type. Everything else is refused.
    /// </summary>
    private static void CheckPackageInitializer(IPropertySymbol property, FieldModel field, FieldContext context, PackageInfo package, List<DiagnosticInfo> diagnostics)
    {
        if (!string.Equals(property.ContainingAssembly?.Name, package.AssemblyName, StringComparison.Ordinal))
        {
            return;
        }
        // A redeclared field is refused by the package shape check; its initializer isn't checked again.
        var aronia = AroniaAssemblies(context.Compilation);
        for (var current = property.ContainingType?.BaseType; current is not null && current.SpecialType != SpecialType.System_Object && (current.ContainingAssembly is not { } assembly || !aronia.Contains(assembly)); current = current.BaseType)
        {
            if (current.GetMembers().OfType<IPropertySymbol>().Any(p => p.Name == property.Name && IsRedeclarableProperty(p)))
            {
                return;
            }
        }
        if (property.IsAbstract)
        {
            return;
        }
        var syntax = SyntaxIn<PropertyDeclarationSyntax>(context.Compilation, property.DeclaringSyntaxReferences);
        if (syntax is null)
        {
            return;
        }
        var initializer = syntax.Initializer?.Value;
        var hasDefault = HasAttribute(property, DefaultAttribute);
        var owner = $"{property.ContainingType?.Name}.{property.Name}";
        void Fail(string reason) => ReportPackage(diagnostics, property.Locations.FirstOrDefault() ?? syntax.GetLocation(), owner, package, reason);
        var listField = field.Kind is "list" or "refs" or "components" or "objects";

        if (initializer is null)
        {
            if (listField)
            {
                Fail("a list field needs an initializer: a new C# instance has null, while the site records [] (write '= []')");
                return;
            }
            if (field.ClrNullable || field.Required)
            {
                return;
            }
            if (!hasDefault)
            {
                // ResolveDefault gives a default only for kinds whose C# default is recordable: false, zero, or the enum member with value 0.
                return;
            }
            var defaultActual = CSharpDefaultValue(property, field, context, out var defaultProblem);
            if (defaultActual is null)
            {
                Fail($"{defaultProblem ?? "a new C# instance has a different value"}: write an initializer matching [Default(…)] or change [Default]");
            }
            else if (!defaultActual.Equals(field.Default))
            {
                Fail("its [Default] doesn't match what a new C# instance has without an initializer; add the initializer or change [Default]");
            }
            return;
        }

        var semantic = SemanticModelOf(context.Compilation, initializer);
        if (semantic is null)
        {
            Fail("its initializer's syntax isn't part of this compilation: write a constant of the field's own type, or use [Default(…)]");
            return;
        }
        if (field.ClrNullable)
        {
            if (!IsNullOrDefault(initializer, semantic, property.Type))
            {
                Fail("a nullable field's initializer must be null: the site records null, so write '= null' or '= default'");
            }
            return;
        }

        var actual = PackageInitializerValue(property, field, context, initializer, semantic, out var problem);
        if (actual is null)
        {
            var message = problem ?? "its initializer isn't a form the site can record";
            if (!message.Contains("write", StringComparison.Ordinal) && !message.Contains("make", StringComparison.Ordinal) && !message.Contains("mark", StringComparison.Ordinal))
            {
                message += ": write a constant of the field's own type, or mark the value with [Default(…)]";
            }
            Fail(message);
            return;
        }
        if (field.Required)
        {
            // A required field is always present in a stored value; the manifest records no default for it.
            return;
        }
        FieldDefault? recorded;
        if (hasDefault)
        {
            recorded = field.Default;
        }
        else
        {
            recorded = PackageRecordedDefault(property, field, context, out var missing);
            if (recorded is null)
            {
                Fail(field.Kind == "enum"
                    ? "the enum has no member with value 0, so the site records no default: make the field required or nullable, or mark it [Default(…)]"
                    : field.Kind == "object"
                        ? "the plain object has required fields, so the site records no default for it: make those fields optional, or make this field required or nullable"
                        : missing ?? "the site can't record a default for this field: make it required or nullable, or mark it [Default(…)]");
                return;
            }
        }
        if (actual.Equals(recorded))
        {
            return;
        }
        if (listField)
        {
            Fail(hasDefault
                ? "its initializer doesn't match [Default(…)]: write the collection expression [Default] names, or remove [Default] and write '= []'"
                : "its initializer doesn't match the default the site records: write '= []'");
        }
        else if (actual.Equals(FieldDefault.None))
        {
            Fail("a new C# instance has null for this field, while the site records a default: write the default value or make the field nullable or required");
        }
        else if (hasDefault)
        {
            Fail("its initializer doesn't match [Default(…)]: write the initializer to match [Default(…)] or change [Default]");
        }
        else if (field.Kind == "enum")
        {
            Fail("its initializer isn't the enum member with value 0, which is what the site records: write [Default(…)] for this member or initialize it to the member with value 0");
        }
        else
        {
            Fail("its initializer doesn't match the default the site records: write [Default(…)] with this value, or initialize it to the default the site records");
        }
    }

    private static bool IsNullOrDefault(ExpressionSyntax initializer, SemanticModel semantic, ITypeSymbol fieldType)
    {
        while (initializer is ParenthesizedExpressionSyntax parenthesized)
        {
            initializer = parenthesized.Expression;
        }
        if (initializer is LiteralExpressionSyntax literal && (literal.IsKind(SyntaxKind.NullLiteralExpression) || literal.IsKind(SyntaxKind.DefaultLiteralExpression)))
        {
            return true;
        }
        if (initializer is DefaultExpressionSyntax { Type: { } typeSyntax })
        {
            var specified = semantic.GetTypeInfo(typeSyntax).Type;
            return specified is not null && SymbolEqualityComparer.Default.Equals(specified, fieldType);
        }
        return false;
    }

    private static FieldDefault? PackageInitializerValue(IPropertySymbol property, FieldModel field, FieldContext context, ExpressionSyntax initializer,
        SemanticModel semantic, out string? problem)
    {
        problem = null;
        var enumModel = field.EnumName is not null && context.Enums is { } enums && enums.TryGetValue(field.EnumName, out var foundEnum) ? foundEnum : null;
        if (field.Kind is "list" or "refs" or "components" or "objects")
        {
            if (initializer is not CollectionExpressionSyntax collection)
            {
                problem = "a list's initializer must be a collection expression: write '= []', or the constants [Default] names";
                return null;
            }
            if (field.Kind != "list" && collection.Elements.Count > 0)
            {
                problem = "a list of references, components or plain objects starts empty: write '= []'";
                return null;
            }
            var items = new List<FieldDefault>();
            foreach (var element in collection.Elements)
            {
                if (element is not ExpressionElementSyntax expression)
                {
                    problem = "a list's items must be constants: write '= []', or constants matching [Default]";
                    return null;
                }
                var itemConstant = semantic.GetConstantValue(expression.Expression);
                if (!itemConstant.HasValue || itemConstant.Value is null)
                {
                    problem = "each item of a list must be a constant of its item type: write '= []', or constants matching [Default]";
                    return null;
                }
                var item = DefaultFromValue(field.ItemAccessor ?? "", itemConstant.Value, property.Type, enumModel, fromList: true, out var itemProblem);
                if (item is null)
                {
                    problem = $"{itemProblem ?? "an item has no default the manifest can record"}: write '= []', or constants matching [Default]";
                    return null;
                }
                items.Add(item);
            }
            return FieldDefault.List(items.ToEquatableArray());
        }
        if (field.Kind == "richText")
        {
            var symbolName = semantic.GetSymbolInfo(initializer).Symbol?.ToDisplayString();
            if (symbolName == "Aronia.RichText.Empty" ||
                (symbolName is not null && symbolName.StartsWith("Aronia.RichText<", StringComparison.Ordinal) && symbolName.EndsWith(">.Empty", StringComparison.Ordinal)))
            {
                return FieldDefault.EmptyRichText;
            }
            problem = "rich text can't be initialized by a constant: write '= RichText.Empty', or make the field required or nullable";
            return null;
        }
        if (field.Kind == "object")
        {
            switch (initializer)
            {
                case ImplicitObjectCreationExpressionSyntax implicitNew:
                    if (implicitNew.ArgumentList.Arguments.Count > 0)
                    {
                        problem = "a plain object starts with no arguments: write '= new()'";
                        return null;
                    }
                    if (implicitNew.Initializer is not null)
                    {
                        problem = "a plain object starts without an object or collection initializer: write '= new()'";
                        return null;
                    }
                    return field.ObjectName is null ? null : FieldDefault.Object(field.ObjectName);
                case ObjectCreationExpressionSyntax created:
                    if (created.ArgumentList is { Arguments.Count: > 0 })
                    {
                        problem = "a plain object starts with no arguments: write '= new()' or '= new X()'";
                        return null;
                    }
                    if (created.Initializer is not null)
                    {
                        problem = "a plain object starts without an object or collection initializer: write '= new()' or '= new X()'";
                        return null;
                    }
                    var createdType = semantic.GetTypeInfo(created).Type;
                    if (createdType is null || !SymbolEqualityComparer.Default.Equals(createdType, property.Type))
                    {
                        var ownType = property.Type.Name;
                        problem = $"a plain object field must be created with its own type '{ownType}': write '= new {ownType}()' or '= new()'";
                        return null;
                    }
                    return field.ObjectName is null ? null : FieldDefault.Object(field.ObjectName);
                default:
                    problem = "a plain object starts with '= new()' or '= new X()' of its own type: write '= new()' or '= new X()'";
                    return null;
            }
        }
        var constant = semantic.GetConstantValue(initializer);
        if (constant.HasValue)
        {
            return constant.Value is null
                ? FieldDefault.None
                : DefaultFromValue(field.Accessor, constant.Value, property.Type, enumModel, fromList: false, out problem);
        }
        if (field.Accessor == "string" && semantic.GetSymbolInfo(initializer).Symbol?.ToDisplayString() == "string.Empty")
        {
            return new FieldDefault("string", "");
        }
        problem = "its initializer must be a constant of the field's own type, null or default: write one of those, or mark the value with [Default(…)]";
        return null;
    }

    private static FieldDefault? PackageRecordedDefault(IPropertySymbol property, FieldModel field, FieldContext context, out string? problem)
    {
        problem = null;
        var enumModel = field.EnumName is not null && context.Enums is { } enums && enums.TryGetValue(field.EnumName, out var foundEnum) ? foundEnum : null;
        switch (field.Accessor)
        {
            case "refs" or "components" or "list" or "objects":
                return FieldDefault.EmptyList;
            case "string" or "slug":
                return new FieldDefault("string", "");
            case "bool":
                return new FieldDefault("bool", "false");
            case "int32" or "int64" or "double":
                return new FieldDefault("number", "0");
            case "decimal":
                return new FieldDefault("decimal", "0");
            case "enum":
                return EnumDefault(property.Type, enumModel, 0m);
            case "richText":
                return FieldDefault.EmptyRichText;
            case "object":
                var objectModel = field.ObjectName is not null && context.Objects.TryGetValue(field.ObjectName, out var foundObject) ? foundObject : null;
                if (objectModel is not null && objectModel.Fields.All(f => !f.Required))
                {
                    return FieldDefault.Object(objectModel.FullName);
                }
                problem = "the plain object has required fields, so the site records no default for it: make those fields optional, or make this field required or nullable";
                return null;
            default:
                problem = "the site can't record a default for this field: make it required or nullable, or mark it [Default(…)]";
                return null;
        }
    }

    private static FieldDefault? CSharpDefaultValue(IPropertySymbol property, FieldModel field, FieldContext context, out string? problem)
    {
        var enumModel = field.EnumName is not null && context.Enums is { } enums && enums.TryGetValue(field.EnumName, out var found) ? found : null;
        return CSharpDefaultValue(property.Type, field.Accessor, field.ClrNullable, enumModel, out problem);
    }

    private static FieldDefault? CSharpDefaultValue(ITypeSymbol propertyType, string accessor, bool clrNullable, EnumModel? enumModel, out string? problem)
    {
        problem = null;
        if (clrNullable)
        {
            return FieldDefault.None;
        }
        switch (accessor)
        {
            case "string" or "richText" or "object" or "list" or "refs" or "components" or "objects" or "ref" or "asset" or "component" or "link" or "blob" or "json":
                problem = "a new C# instance has null for this field";
                return null;
            case "slug":
                return new FieldDefault("string", "");
            case "bool":
                return new FieldDefault("bool", "false");
            case "int32" or "int64" or "double":
                return new FieldDefault("number", "0");
            case "decimal":
                return new FieldDefault("decimal", "0");
            case "enum":
                var enumDefault = EnumDefault(propertyType, enumModel, 0m);
                if (enumDefault is null)
                {
                    problem = "the enum has no member with value 0, so a new C# instance's value can't be recorded";
                }
                return enumDefault;
            default:
                problem = "a new C# instance's value can't be recorded as the field's default";
                return null;
        }
    }

    /// <summary>A decimal in the wire's canonical form: invariant culture, no exponent, no trailing zeros.</summary>
    internal static string FormatDecimal(decimal value) =>
        value.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The numeric value of an enum member or constant as a decimal, so every underlying type fits, including
    /// <c>ulong</c> values above <see cref="long.MaxValue"/>. The generator only compares values (duplicate
    /// members, zero and constant defaults, starting content); the manifest stores member keys, not values.
    /// </summary>
    internal static decimal EnumValue(object? value) =>
        Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The default of an enum field: the key of the member with <paramref name="value"/>, or none.</summary>
    private static FieldDefault? EnumDefault(ITypeSymbol type, EnumModel? model, decimal value)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }
        var member = type.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(f => f.IsConst && f.HasConstantValue && EnumValue(f.ConstantValue) == value);
        return member is null || model is null ? null : new FieldDefault("enum", EnumMemberKey(member));
    }

    /// <summary>An enum member's key: its <c>[EnumKey]</c>, else its camelCase name.</summary>
    internal static string EnumMemberKey(IFieldSymbol member) =>
        member.GetAttributes()
            .Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.EnumKeyAttribute" && a.ConstructorArguments.Length == 1)
            .Select(a => a.ConstructorArguments[0].Value as string)
            .FirstOrDefault() ?? CamelCase(member.Name);

    private static readonly Regex DateFormatPattern = new(@"^(?:yyyy|MM|dd)(?:[/-](?:yyyy|MM|dd))*\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads a page type's static <c>Route</c> builder chain into manifest tokens: <c>parent</c>, <c>slug</c>,
    /// <c>literal:{segment}</c>, <c>field:{key}</c> or <c>field:{key}:{format}</c>, <c>ref:{field}:{targetField}</c> and
    /// <c>mount:{settingsType}:{field}</c>. Rules on the page's own fields are checked here; rules on other types
    /// (the mount's singleton, the reference's targets) once every type is known (<see cref="ModelResolver"/>).
    /// </summary>
    private static ImmutableArray<string> ParseRoute(INamedTypeSymbol type, Compilation compilation, List<FieldModel> fields, List<DiagnosticInfo> diagnostics, bool metadata)
    {
        ImmutableArray<string> tree = ["parent", "slug"];
        var route = type.GetMembers("Route").OfType<IPropertySymbol>().FirstOrDefault(p => p.IsStatic);
        if (route is null)
        {
            return tree;
        }

        var location = route.Locations.FirstOrDefault();
        void Report(string message) => diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedRoutePattern, location, type.Name, message));

        var syntax = metadata ? null : SyntaxIn<PropertyDeclarationSyntax>(compilation, route.DeclaringSyntaxReferences);
        var expression = syntax?.Initializer?.Value ?? syntax?.ExpressionBody?.Expression;
        var steps = new List<(string Name, InvocationExpressionSyntax Invocation)>();
        var sawFor = false;
        while (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } invocation)
        {
            var name = access.Name.Identifier.ValueText;
            if (name == "For")
            {
                sawFor = true;
                break;
            }
            steps.Insert(0, (name, invocation));
            expression = access.Expression;
        }
        if (!sawFor || syntax is null)
        {
            Report("declare it as RoutePattern.For<T>() followed by builder steps");
            return tree;
        }

        var model = SemanticModelOf(compilation, syntax);
        if (model is null)
        {
            Report("declare it as RoutePattern.For<T>() followed by builder steps");
            return tree;
        }
        var tokens = new List<string>();
        foreach (var (name, invocation) in steps)
        {
            var args = invocation.ArgumentList.Arguments;
            switch (name)
            {
                case "Parent" when args.Count == 0:
                    tokens.Add("parent");
                    break;
                case "Slug" when args.Count == 0:
                    tokens.Add("slug");
                    break;
                case "Literal" when args.Count == 1 && model.GetConstantValue(args[0].Expression).Value is string literal:
                    foreach (var segment in literal.Split('/'))
                    {
                        if (!SlugRule.IsValid(segment))
                        {
                            Report($"the literal '{literal}' must be {SlugRule.Description} (and '/')");
                        }
                        tokens.Add("literal:" + segment);
                    }
                    break;
                case "Segment" when args.Count == 2 && args[1].Expression is LambdaExpressionSyntax selector:
                {
                    // A segment from a referenced entry: the reference, then the target's field.
                    if (SelectedProperty(model, args[0].Expression) is not { } reference || SelectedProperty(model, selector) is not { } target)
                    {
                        Report("a reference segment is .Segment(p => p.Reference, r => r.Field)");
                        break;
                    }
                    var field = fields.FirstOrDefault(f => f.PropertyName == reference.Name && !f.BuiltIn);
                    if (field is not { Kind: "ref", Required: true })
                    {
                        Report($"'{reference.Name}' must be a required Ref<T> for a segment taken from a referenced entry");
                    }
                    tokens.Add($"ref:{CamelCase(reference.Name)}:{CamelCase(target.Name)}");
                    break;
                }
                case "Segment" when args.Count is 1 or 2:
                {
                    if (SelectedProperty(model, args[0].Expression) is not { } property)
                    {
                        Report("a field segment is .Segment(p => p.Field) or, for a date, .Segment(p => p.Date, \"yyyy\")");
                        break;
                    }
                    var format = args.Count == 2 ? model.GetConstantValue(args[1].Expression).Value as string : null;
                    var field = fields.FirstOrDefault(f => f.PropertyName == property.Name && !f.BuiltIn);
                    if (field is null || !field.Required || field.Kind is not ("text" or "slug" or "number" or "enum" or "date"))
                    {
                        Report($"'{property.Name}' must be a required text, slug, number, enum or date field to be a segment");
                    }
                    else if (field.Kind == "date" && (format is null || !DateFormatPattern.IsMatch(format)))
                    {
                        Report($"the date segment '{property.Name}' needs a format made of yyyy, MM and dd (\"yyyy\", \"yyyy/MM\")");
                    }
                    else if (field.Kind != "date" && format is not null)
                    {
                        Report($"only date segments take a format ('{property.Name}' isn't a date)");
                    }
                    tokens.Add("field:" + CamelCase(property.Name) + (format is null ? "" : ":" + format));
                    break;
                }
                case "MountedAt" when args.Count == 1:
                {
                    var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                    var settings = method?.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
                    var settingsKey = settings?.GetAttributes()
                        .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() is EntryAttribute or PageAttribute)?
                        .ConstructorArguments.FirstOrDefault().Value as string;
                    if (settingsKey is null || SelectedProperty(model, args[0].Expression) is not { } page)
                    {
                        Report("mount it as .MountedAt<TSettings>(s => s.Page), where TSettings is a [Singleton] entry type");
                        break;
                    }
                    tokens.Add($"mount:{settingsKey}:{CamelCase(page.Name)}");
                    break;
                }
                default:
                    Report($"'.{name}(…)' isn't a route pattern step");
                    break;
            }
        }

        // The shape: a tree page is exactly .Parent().Slug(); anything else ends with .Slug(), has at most one anchor,
        // a mount comes first, and only literals come before a reference segment.
        var anchors = tokens.Count(t => t.StartsWith("mount:", StringComparison.Ordinal) || t.StartsWith("ref:", StringComparison.Ordinal));
        if (tokens.Contains("parent") && !tokens.SequenceEqual(tree))
        {
            Report("a tree page's pattern is .Parent().Slug(); mounts, literals and segments are for collections");
        }
        else if (tokens.Count(t => t == "slug") != 1 || tokens.LastOrDefault() != "slug")
        {
            Report("a pattern ends with .Slug(), once, so every page's path is its own");
        }
        else if (anchors > 1)
        {
            Report("a pattern has at most one anchor: .MountedAt or one segment from a referenced entry, not both or two");
        }
        else if (tokens.FindIndex(t => t.StartsWith("mount:", StringComparison.Ordinal)) > 0)
        {
            Report(".MountedAt comes first in a pattern");
        }
        else if (tokens.FindIndex(t => t.StartsWith("ref:", StringComparison.Ordinal)) is var r and > 0 &&
            tokens.Take(r).Any(t => !t.StartsWith("literal:", StringComparison.Ordinal)))
        {
            Report("only literals can come before a segment taken from a referenced entry (it anchors the routes)");
        }
        return tokens.ToImmutableArray();
    }

    /// <summary>The property a selector lambda (<c>x =&gt; x.Property</c>) reads, or null.</summary>
    private static IPropertySymbol? SelectedProperty(SemanticModel model, ExpressionSyntax expression)
    {
        var body = expression switch
        {
            SimpleLambdaExpressionSyntax lambda => lambda.ExpressionBody,
            ParenthesizedLambdaExpressionSyntax lambda => lambda.ExpressionBody,
            _ => null,
        };
        while (body is PostfixUnaryExpressionSyntax { RawKind: (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.SuppressNullableWarningExpression } bang)
        {
            body = bang.Operand;
        }
        return body is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax } access ? model.GetSymbolInfo(access).Symbol as IPropertySymbol : null;
    }

    private static bool IsInCompilation(INamedTypeSymbol type, Compilation compilation) =>
        type.Locations.Any(l => l.IsInSource && l.SourceTree is { } tree && compilation.SyntaxTrees.Contains(tree));

    private static bool IsFromContentPackage(IPropertySymbol property, HashSet<IAssemblySymbol> aronia) =>
        property.ContainingAssembly is { } assembly && HasContentPackage(assembly) && !aronia.Contains(assembly);

    private static void CheckFieldDeclarations(INamedTypeSymbol type, Compilation compilation, List<DiagnosticInfo> diagnostics, Location? location)
    {
        var aronia = AroniaAssemblies(compilation);
        var chain = new List<INamedTypeSymbol>();
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            chain.Insert(0, current);
        }
        var fields = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
        foreach (var t in chain)
        {
            foreach (var property in t.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsIndexer || property.Name == "EqualityContract" ||
                    property.ExplicitInterfaceImplementations.Length > 0)
                {
                    continue;
                }
                if (fields.TryGetValue(property.Name, out var baseField))
                {
                    if (IsFieldProperty(property))
                    {
                        if (property.OverriddenProperty is null && !IsFromContentPackage(baseField, aronia))
                        {
                            WarnDroppedFieldRules(baseField, property, diagnostics);
                        }
                        fields[property.Name] = property;
                    }
                    else if (!IsFromContentPackage(baseField, aronia))
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.HiddenField, property.Locations.FirstOrDefault() ?? location,
                            $"{property.ContainingType?.Name}.{property.Name}", $"{baseField.ContainingType?.Name}.{baseField.Name}"));
                    }
                }
                else if (IsFieldProperty(property))
                {
                    fields[property.Name] = property;
                }
            }
        }
    }

    private static void WarnDroppedFieldRules(IPropertySymbol baseField, IPropertySymbol derived, List<DiagnosticInfo> diagnostics)
    {
        var ownFamilies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in derived.GetAttributes())
        {
            if (attribute.AttributeClass is { } attributeClass)
            {
                ownFamilies.Add(ModelAttributes.Family(attributeClass));
            }
        }
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in EffectiveAttributes(baseField))
        {
            if (attribute.AttributeClass is not { } attributeClass)
            {
                continue;
            }
            var name = attributeClass.ToDisplayString();
            if (name is not ("Aronia.VisibilityAttribute" or "Aronia.PersonalDataAttribute") &&
                !name.StartsWith("Aronia.RequiresPermissionAttribute<", StringComparison.Ordinal))
            {
                continue;
            }
            var family = ModelAttributes.Family(attributeClass);
            if (!ownFamilies.Contains(family) && reported.Add(family))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.HiddenFieldRule, derived.Locations.FirstOrDefault(),
                    $"{derived.ContainingType?.Name}.{derived.Name}", baseField.ContainingType?.Name ?? "", baseField.Name, AttributeName(attributeClass)));
            }
        }
    }

    internal static IEnumerable<IPropertySymbol> FieldProperties(INamedTypeSymbol type)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            chain.Insert(0, current);
        }

        var names = new List<string>();
        var fields = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
        foreach (var t in chain)
        {
            foreach (var property in t.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsIndexer || property.Name == "EqualityContract" ||
                    property.ExplicitInterfaceImplementations.Length > 0)
                {
                    continue;
                }
                if (fields.TryGetValue(property.Name, out _))
                {
                    if (IsFieldProperty(property))
                    {
                        fields[property.Name] = property;
                    }
                }
                else if (IsFieldProperty(property))
                {
                    fields[property.Name] = property;
                    names.Add(property.Name);
                }
            }
        }
        foreach (var name in names)
        {
            yield return fields[name];
        }
    }

    /// <summary>
    /// A property's attributes as inheritance uses them: an override of a field inherits the attributes the base
    /// declares and repeated attributes replace them, except <c>[RenamedFrom]</c> which adds earlier keys; a new
    /// declaration keeps only its own. For every other symbol, its own attributes.
    /// </summary>
    internal static IReadOnlyList<AttributeData> EffectiveAttributes(ISymbol symbol) => ModelAttributes.Effective(symbol);

    /// <summary>The type itself, its base types and every interface it implements, as fully qualified names.</summary>
    private static IEnumerable<string> ImplementedNames(INamedTypeSymbol type)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            names.Add(CSharpNames.FullName(current));
        }
        foreach (var i in type.AllInterfaces)
        {
            names.Add(CSharpNames.FullName(i));
        }
        return names;
    }

    private static bool ImplementsPageOfSelf(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(i =>
            i.OriginalDefinition.ToDisplayString() == "Aronia.IPage<TSelf>" &&
            SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));

    private static bool Implements(INamedTypeSymbol type, string interfaceName) =>
        type.AllInterfaces.Any(i => i.ToDisplayString() == interfaceName);

    internal static bool HasAttribute(ISymbol symbol, string name) =>
        EffectiveAttributes(symbol).Any(a => a.AttributeClass?.ToDisplayString() == name);

    private static bool HasOwnAttribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == name);

    /// <summary>An attribute's short name, without <c>Attribute</c> or a generic arity suffix, for messages.</summary>
    private static string AttributeName(INamedTypeSymbol type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        if (tick >= 0)
        {
            name = name.Substring(0, tick);
        }
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name.Substring(0, name.Length - "Attribute".Length) : name;
    }

    /// <summary>Why the generator can't write a computed property's getter, or null when it can.</summary>
    private static string? GuardProblem(INamedTypeSymbol type, IPropertySymbol property, Compilation compilation)
    {
        var method = ComputeMethod(property.Name);
        var shown = property.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        if (!property.IsPartialDefinition || property.PartialImplementationPart is not null)
        {
            return $"with a [Visibility] it is partial, so that a reader it doesn't admit gets nothing from an instance either: write 'public partial {shown} {property.Name} {{ get; }}' and compute the value in 'private {shown} {method}()'";
        }
        if (type.ContainingType is not null || !IsPartial(type))
        {
            return "a partial computed property is on a partial type that isn't inside another";
        }
        var computes = type.GetMembers(method).OfType<IMethodSymbol>().Where(m => m.Parameters.Length == 0 && m.TypeParameters.Length == 0).ToList();
        return computes.Count == 1 && computes[0] is { ReturnsVoid: false, DeclaredAccessibility: Accessibility.Private } found
            && compilation.HasImplicitConversion(found.ReturnType, property.Type)
            ? null
            : $"its value comes from a private method without parameters: 'private {shown} {method}()'";
    }

    /// <summary>The method that computes a partial computed property's value.</summary>
    public static string ComputeMethod(string property) => "Compute" + property;

    private static bool IsPartial(INamedTypeSymbol type) =>
        type.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax t &&
            t.Modifiers.Any(m => m.ValueText == "partial"));

    /// <inheritdoc cref="CamelCaseNames.Of"/>
    public static string CamelCase(string name) => CamelCaseNames.Of(name);
}
