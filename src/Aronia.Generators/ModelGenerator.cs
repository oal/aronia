using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Aronia.Generators;

/// <summary>
/// Turns the content types and sites of a model assembly into a registry, serializers and the schema manifest.
/// The manifest is emitted as a constant (<c>aronia.schema.g.cs</c>); the build target copies it into the
/// committed <c>aronia.schema.json</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ModelGenerator : IIncrementalGenerator
{
    /// <summary>The manifest format version. Bump it only for incompatible changes; additions keep the version.</summary>
    public const int ManifestFormatVersion = 1;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var pages = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelParser.PageAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => ModelParser.ParseType((INamedTypeSymbol)ctx.TargetSymbol, ctx.Attributes[0], ctx.SemanticModel.Compilation));

        var entries = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelParser.EntryAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => ModelParser.ParseType((INamedTypeSymbol)ctx.TargetSymbol, ctx.Attributes[0], ctx.SemanticModel.Compilation));

        var components = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelParser.ComponentAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => ModelParser.ParseType((INamedTypeSymbol)ctx.TargetSymbol, ctx.Attributes[0], ctx.SemanticModel.Compilation));

        var assets = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelParser.AssetAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => ModelParser.ParseType((INamedTypeSymbol)ctx.TargetSymbol, ctx.Attributes[0], ctx.SemanticModel.Compilation));

        var builtIns = context.CompilationProvider.Select(static (c, _) => ModelParser.ParseBuiltIns(c));
        var groups = context.CompilationProvider.Select(static (c, _) => ModelParser.ParseGroups(c));

        var sites = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelParser.SiteAttribute,
            static (node, _) => node is ClassDeclarationSyntax,
            static (ctx, _) => ModelParser.ParseSite((INamedTypeSymbol)ctx.TargetSymbol, ctx.Attributes[0]));

        var markers = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null } c && c.Modifiers.Any(m => m.ValueText == "partial"),
                static (ctx, _) => ctx.SemanticModel.GetDeclaredSymbol(ctx.Node) is INamedTypeSymbol symbol ? ModelParser.ParseMarker(symbol) : null)
            .Where(static m => m is not null);

        // A type declared across several partial files appears once per declaration; keep one.
        var types = pages.Collect().Combine(entries.Collect()).Combine(components.Collect()).Combine(assets.Collect())
            .Select(static (all, _) => all.Left.Left.Left.Concat(all.Left.Left.Right).Concat(all.Left.Right).Concat(all.Right)
                .GroupBy(t => t.FullName).Select(g => g.First())
                .ToEquatableArray());

        var allSites = sites.Collect().Select(static (s, _) => s.GroupBy(x => x.Namespace + "." + x.ClassName).Select(g => g.First()).ToEquatableArray());
        var allMarkers = markers.Collect().Select(static (m, _) => m.GroupBy(x => x!.FullName).Select(g => g.First()!).ToEquatableArray());

        // Label translations: Labels.{language}.resx files the Aronia build passes as additional files.
        var labels = context.AdditionalTextsProvider
            .Where(static f => LabelFiles.IsLabelFile(f.Path))
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (pair, ct) =>
            {
                var file = pair.Left;
                var package = pair.Right.GetOptions(file).TryGetValue(LabelFiles.PackageAssemblyOption, out var assembly) && assembly.Length > 0 ? assembly : null;
                return LabelFiles.Parse(file, package, ct);
            })
            .Collect()
            .Select(static (l, _) => l.OrderBy(x => x.Path, StringComparer.Ordinal).ToEquatableArray());

        // The packages are read in their own incremental step, keyed on the Include markers and the metadata references;
        // its output holds equatable models, never a Compilation or a symbol.
        var packageIncludes = allMarkers
            .Select(static (markers, _) => markers.Count == 1
                ? new PackageInput(markers[0].Includes, markers[0].Excludes, markers[0].Allowed)
                : default)
            .WithTrackingName("PackageIncludes");
        var packages = packageIncludes.Combine(context.MetadataReferencesProvider.Collect())
            .Select(static (input, _) =>
            {
                if (input.Left is null || input.Left.Includes.Count == 0 && input.Left.Excludes.Count == 0 && input.Left.Allowed.Count == 0)
                {
                    return new PackageReadResult(default, default);
                }
                var diagnostics = new List<DiagnosticInfo>();
                var read = ModelParser.ReadIncludedPackages(input.Left.Includes.Items, input.Left.Excludes.Items, input.Left.Allowed.Items,
                    input.Right, diagnostics);
                return new PackageReadResult(read.Types, diagnostics.ToEquatableArray(), read.Assemblies, read.Excluded);
            })
            .WithTrackingName("Packages");
        var sourcePackage = context.CompilationProvider
            .Select(static (compilation, _) => ModelParser.ReadPackage(compilation.Assembly, metadata: false))
            .WithTrackingName("SourcePackage");
        var sourcePackageChecks = context.CompilationProvider
            .Combine(sourcePackage)
            .Select(static (input, _) => input.Right is null ? default(EquatableArray<DiagnosticInfo>) : ModelParser.CheckPackageAssembly(input.Left))
            .WithTrackingName("SourcePackageChecks");

        var contentPackageProperty = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) => provider.GlobalOptions.TryGetValue("build_property.AroniaContentPackage", out var value) ? value : "")
            .WithTrackingName("ContentPackageProperty");
        var emitInput = types.Combine(builtIns).Combine(allSites).Combine(allMarkers).Combine(labels).Combine(groups).Combine(packages).Combine(sourcePackage).Combine(sourcePackageChecks).Combine(contentPackageProperty)
            .WithTrackingName("EmitInput");
        context.RegisterSourceOutput(emitInput, static (spc, input) =>
        {
            var (((((((((typeModels, builtInModels), siteModels), markerModels), labelFiles), groupModels), packageModels), sourcePackageModel), packageCheckModels), contentPackageProperty) = input;
            Emit(spc, typeModels, builtInModels, siteModels, markerModels, labelFiles, groupModels, packageModels, sourcePackageModel, packageCheckModels, contentPackageProperty);
        });
    }

    private static void Emit(SourceProductionContext context, EquatableArray<TypeModel> declared, EquatableArray<TypeModel> builtIns, EquatableArray<SiteModel> sites, EquatableArray<ModelMarker> markers,
        EquatableArray<LabelFile> labelFiles, GroupsModel groups, PackageReadResult packages, PackageInfo? sourcePackage, EquatableArray<DiagnosticInfo> sourcePackageChecks, string contentPackageProperty)
    {
        if (sourcePackage is not null)
        {
            EmitPackage(context, declared, sites, labelFiles.Where(f => f.Package is null).ToEquatableArray(), sourcePackage, sourcePackageChecks, contentPackageProperty);
            return;
        }
        var declaredAll = declared;
        if (packages.Types.Count > 0)
        {
            declaredAll = declared.Concat(packages.Types).ToEquatableArray();
        }
        var markerExcludes = markers.SelectMany(m => m.Excludes).GroupBy(e => e.FullName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var excludedComponents = new Dictionary<string, ExcludedComponent>(StringComparer.Ordinal);
        foreach (var fullName in packages.Excluded.Items)
        {
            if (markerExcludes.TryGetValue(fullName, out var exclude))
            {
                excludedComponents[fullName] = new ExcludedComponent(exclude.TypeName, exclude.Location);
            }
        }
        var includeDiagnostics = packages.Diagnostics.Concat(markers.SelectMany(m => m.Diagnostics)).ToList();
        var resolved = ModelResolver.Resolve(declaredAll.Items, builtIns.Items, excludedComponents.Count > 0 ? excludedComponents : null);
        var types = resolved.Types;
        var hasErrors = false;
        var seen = new HashSet<DiagnosticInfo>();
        foreach (var diagnostic in ModelParser.CheckVisibility(declaredAll, groups))
        {
            context.ReportDiagnostic(diagnostic);
            hasErrors = true;
        }
        foreach (var diagnostic in includeDiagnostics.Concat(declaredAll.SelectMany(t => t.Diagnostics)).Concat(sites.SelectMany(s => s.Diagnostics)).Concat(groups.Diagnostics))
        {
            hasErrors |= diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error;
            if (seen.Add(diagnostic))
            {
                context.ReportDiagnostic(diagnostic.ToDiagnostic());
            }
        }
        foreach (var diagnostic in resolved.Diagnostics)
        {
            context.ReportDiagnostic(diagnostic);
            hasErrors |= diagnostic.Severity == DiagnosticSeverity.Error;
        }

        // Whatever else is wrong with the model: a partial property without its getter would be one error more for each.
        var guarded = types.Where(t => t.Computed.Any(c => c.GuardedType is not null)).ToList();
        var guardedFiles = CSharpNames.FileNames(guarded.Select(t => (t.FullName, CSharpNames.FileName(t.FullName))));
        foreach (var type in guarded)
        {
            context.AddSource($"{guardedFiles[type.FullName]}.Computed.g.cs", EmitGuarded(type));
        }

        foreach (var group in types.GroupBy(t => t.Key, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            foreach (var type in group)
            {
                if (type.PackageAssembly is { } package)
                {
                    context.ReportDiagnostic(Diagnostic.Create(Diagnostics.ContentPackageError, type.Location?.ToLocation(), type.Name, package,
                        $"The key '{group.Key}' is used by more than one content type ({Diagnostics.DuplicateKey.Id})"));
                }
                else
                {
                    context.ReportDiagnostic(Diagnostic.Create(Diagnostics.DuplicateKey, type.Location?.ToLocation(), group.Key, "content type"));
                }
            }
            hasErrors = true;
        }

        foreach (var group in sites.GroupBy(s => s.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            foreach (var site in group)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.DuplicateKey, site.Location?.ToLocation(), group.Key, "site"));
            }
            hasErrors = true;
        }

        var written = sites.Where(s => !s.HasErrors).ToList();
        var siteFiles = CSharpNames.FileNames(written.Select(s => (s.Namespace + "." + s.ClassName, s.ClassName)));
        foreach (var site in written)
        {
            context.AddSource($"{siteFiles[site.Namespace + "." + site.ClassName]}.Site.g.cs", EmitSite(site));
        }

        if (markers.Count > 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.MultipleContentModels, markers[1].Location?.ToLocation(), markers[0].FullName, markers[1].FullName));
            return;
        }

        if (markers.Count == 0)
        {
            if (types.Count > 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.NoContentModel, types[0].Location?.ToLocation()));
            }
            return;
        }

        // A referenced package's label file carries its assembly name in build metadata, compared case-sensitively.
        var siteLabelFiles = labelFiles.Where(f => f.Package is null || packages.Assemblies.Items.Contains(f.Package, StringComparer.Ordinal));
        var labelList = siteLabelFiles.ToList();
        // A package's own label file is checked in the package's build; nothing in it is an error at the site.
        foreach (var diagnostic in labelList.Where(f => f.Package is null).SelectMany(f => f.Diagnostics))
        {
            context.ReportDiagnostic(diagnostic.ToDiagnostic());
            hasErrors = true;
        }
        JObject? labels = null;
        if (!hasErrors)
        {
            var labelDiagnostics = new List<Diagnostic>();
            labels = LabelFiles.Build(labelList, types, resolved.Objects, resolved.Enums, labelDiagnostics, groups.Groups.Items, sites.Items);
            foreach (var diagnostic in labelDiagnostics)
            {
                context.ReportDiagnostic(diagnostic);
                hasErrors |= diagnostic.Severity == DiagnosticSeverity.Error;
            }
        }

        var marker = markers[0];
        if (hasErrors)
        {
            context.AddSource($"{marker.ClassName}.Model.g.cs", EmitBrokenModel(marker));
            return;
        }

        var orderedTypes = types.OrderBy(t => t.Key, StringComparer.Ordinal).ToList();
        var orderedSites = sites.OrderBy(s => s.Id, StringComparer.Ordinal).ToList();
        var (manifest, hash) = BuildManifest(orderedTypes, orderedSites, resolved.Objects, resolved.Enums, marker.Presets.Items, resolved.Interfaces, labels, groups.Groups.Items);
        context.AddSource("aronia.schema.g.cs", EmitManifest(marker, manifest, hash));
        // The GraphQL schema from the same manifest (the build target writes it to aronia.graphql).
        var graphql = Aronia.GraphQL.Sdl.SdlWriter.Write(manifest);
        foreach (var error in graphql.Errors)
        {
            var collision = Collision(error, orderedTypes, resolved.Objects, resolved.Enums);
            var location = (collision.Location ?? marker.Location)?.ToLocation();
            if (collision.PackageAssembly is { } package)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.ContentPackageError, location, collision.OwnerName, package,
                    $"{error.Message} ({Diagnostics.NameCollision.Id})"));
            }
            else
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.NameCollision, location, error.Name, error.Message));
            }
        }
        if (graphql.Errors.Count == 0)
        {
            context.AddSource("aronia.graphql.g.cs", EmitGraphQL(marker, graphql.Sdl));
        }
        context.AddSource($"{marker.ClassName}.Model.g.cs", EmitModel(marker, orderedTypes, orderedSites, resolved.Objects, resolved.Enums));
    }

    /// <summary>A package's own build: checks what a compiled assembly can express and writes no manifest.</summary>
    private static void EmitPackage(SourceProductionContext context, EquatableArray<TypeModel> declared, EquatableArray<SiteModel> sites,
        EquatableArray<LabelFile> labelFiles, PackageInfo package, EquatableArray<DiagnosticInfo> packageChecks, string contentPackageProperty)
    {
        var hasErrors = false;
        if (labelFiles.Count > 0 && !string.Equals(contentPackageProperty, "true", StringComparison.OrdinalIgnoreCase))
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.LabelsNotPacked, package.PrefixLocation?.ToLocation(), package.AssemblyName));
        }
        if (!ModelParser.IsValidPackagePrefix(package.Prefix))
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.ContentPackageError, package.PrefixLocation?.ToLocation(), "[assembly: ContentPackage]", package.AssemblyName,
                $"its prefix '{package.Prefix}' isn't a valid key (start with a lowercase letter, then letters and digits)"));
            hasErrors = true;
        }
        var seen = new HashSet<DiagnosticInfo>();
        foreach (var diagnostic in declared.SelectMany(t => t.Diagnostics).Concat(sites.SelectMany(s => s.Diagnostics)).Concat(packageChecks))
        {
            if (seen.Add(diagnostic))
            {
                context.ReportDiagnostic(diagnostic.ToDiagnostic());
            }
            hasErrors |= diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error;
        }
        foreach (var diagnostic in ModelResolver.RetiredDiagnostics(declared.Items))
        {
            context.ReportDiagnostic(diagnostic);
        }
        var packageObjects = declared.SelectMany(t => t.Objects).GroupBy(o => o.FullName, StringComparer.Ordinal).Select(g => g.First()).ToList();
        var packageEnums = declared.SelectMany(t => t.Enums).GroupBy(e => e.FullName, StringComparer.Ordinal).Select(g => g.First()).ToList();
        var matchedDiagnostics = new List<Diagnostic>();
        ModelResolver.CheckMatched(declared.Items, packageObjects, matchedDiagnostics, package.AssemblyName, packageBuild: true);
        foreach (var diagnostic in matchedDiagnostics)
        {
            context.ReportDiagnostic(diagnostic);
        }
        foreach (var group in declared.GroupBy(t => t.Key, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            foreach (var type in group)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.DuplicateKey, type.Location?.ToLocation(), group.Key, "content type"));
            }
            hasErrors = true;
        }
        foreach (var diagnostic in labelFiles.SelectMany(f => f.Diagnostics))
        {
            context.ReportDiagnostic(diagnostic.ToDiagnostic());
            hasErrors = true;
        }
        if (!hasErrors)
        {
            var labelDiagnostics = new List<Diagnostic>();
            LabelFiles.Build(labelFiles.Items, declared.Items, packageObjects, packageEnums, labelDiagnostics);
            foreach (var diagnostic in labelDiagnostics)
            {
                context.ReportDiagnostic(diagnostic);
            }
        }
    }

    /// <summary>Builds the manifest text and its hash. The hash covers the manifest rendered without the hash property.</summary>
    internal static (string Json, string Hash) BuildManifest(IReadOnlyList<TypeModel> types, IReadOnlyList<SiteModel> sites, IReadOnlyList<ObjectModel> objects,
        IReadOnlyList<EnumModel>? enums = null, IReadOnlyList<PresetModel>? presets = null, IReadOnlyList<InterfaceModel>? interfaces = null, JObject? labels = null,
        IReadOnlyList<GroupModel>? groups = null)
    {
        var objectNames = objects.ToDictionary(o => o.FullName, o => o, StringComparer.Ordinal);
        var enumNames = (enums ?? []).ToDictionary(e => e.FullName, e => e, StringComparer.Ordinal);
        JObject Build(string? hash)
        {
            var root = new JObject().Add("formatVersion", JNumber.From(ManifestFormatVersion));
            if (hash is not null)
            {
                root.Add("hash", hash);
            }
            root.Add("sites", new JArray(sites.Select(s =>
            {
                var site = new JObject().Add("id", s.Id);
                // Only a labelled site has the member, so a model without labels keeps its manifest.
                if (s.Label is not null)
                {
                    site.Add("label", s.Label);
                }
                site
                    .Add("locales", new JArray(s.Locales.Select(l => (JNode)new JString(l))))
                    .Add("defaultLocale", s.Locales.Count > 0 ? s.Locales[0] : null)
                    .Add("urlStrategy", s.UrlStrategy);
                // Only declared chains are written, so a model without [Fallback] keeps the manifest it had: without
                // the member, every locale falls back to the default locale. The same goes for the fallback options.
                if (s.FallbacksDeclared)
                {
                    site.Add("fallbacks", Fallbacks(s));
                }
                if (s.FallbackRouting != "none")
                {
                    site.Add("fallbackRouting", s.FallbackRouting);
                }
                if (s.FieldFallback)
                {
                    site.Add("fieldFallback", true);
                }
                return (JNode)site;
            })));
            root.Add("types", new JArray(types.Select(t => BuildType(t, objectNames, enumNames))));
            if (objects.Count > 0)
            {
                root.Add("objects", new JArray(objects.Select(o => (JNode)new JObject()
                    .Add("name", o.Name)
                    .Add("fields", new JArray(o.Fields.Select(f => BuildField(f, objectNames, enumNames)))))));
            }
            if (enums is { Count: > 0 })
            {
                root.Add("enums", new JArray(enums.Select(e =>
                {
                    var node = new JObject()
                        .Add("name", e.Name)
                        .Add("values", new JArray(e.Members.Select(m => (JNode)new JString(m.Key))));
                    var renamed = e.Members.Where(m => m.RenamedFrom.Count > 0).ToList();
                    if (renamed.Count > 0)
                    {
                        var map = new JObject();
                        foreach (var member in renamed)
                        {
                            map.Add(member.Key, new JArray(member.RenamedFrom.Select(r => (JNode)new JString(r))));
                        }
                        node.Add("renamedFrom", map);
                    }
                    // Member labels ([Display] on members), only when declared.
                    var labelled = e.Members.Where(m => m.Label is not null).ToList();
                    if (labelled.Count > 0)
                    {
                        var map = new JObject();
                        foreach (var member in labelled)
                        {
                            map.Add(member.Key, member.Label);
                        }
                        node.Add("labels", map);
                    }
                    return (JNode)node;
                })));
            }
            if (presets is { Count: > 0 })
            {
                root.Add("presets", new JArray(presets.Select(p =>
                {
                    var node = new JObject().Add("name", p.Name);
                    if (p.Width > 0)
                    {
                        node.Add("width", JNumber.From(p.Width));
                    }
                    if (p.Height > 0)
                    {
                        node.Add("height", JNumber.From(p.Height));
                    }
                    node.Add("fit", p.Fit);
                    return (JNode)node.Add("formats", new JArray(p.Formats.Select(f => (JNode)new JString(f))));
                })));
            }
            if (interfaces is { Count: > 0 })
            {
                root.Add("interfaces", new JArray(interfaces.Select(i => (JNode)new JObject()
                    .Add("name", i.Name)
                    .Add("kind", i.Kind)
                    .Add("types", new JArray(i.Types.Select(t => (JNode)new JString(t))))
                    .Add("fields", new JArray(i.Fields.Select(f => (JNode)new JString(f)))))));
            }
            // Only a model that declares groups has the member, so a model without them keeps its manifest.
            if (groups is { Count: > 0 })
            {
                root.Add("visibilityGroups", new JArray(groups.Select(g =>
                {
                    var node = new JObject().Add("key", g.Name);
                    if (g.Label is not null)
                    {
                        node.Add("label", g.Label);
                    }
                    if (g.Description is not null)
                    {
                        node.Add("description", g.Description);
                    }
                    if (g.RenamedFrom.Count > 0)
                    {
                        node.Add("renamedFrom", new JArray(g.RenamedFrom.Select(r => (JNode)new JString(r))));
                    }
                    return (JNode)node;
                })));
            }
            if (labels is not null)
            {
                root.Add("labels", labels);
            }
            return root;
        }

        var body = Build(null).Render();
        string hashText;
        using (var sha = SHA256.Create())
        {
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(body));
            hashText = "sha256:" + string.Concat(bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }
        return (Build(hashText).Render(), hashText);
    }

    private static JObject Fallbacks(SiteModel site)
    {
        var result = new JObject();
        foreach (var fallback in site.Fallbacks)
        {
            result.Add(fallback.Locale, new JArray(fallback.Chain.Select(l => (JNode)new JString(l))));
        }
        return result;
    }

    private static JNode BuildType(TypeModel type, IReadOnlyDictionary<string, ObjectModel> objects, IReadOnlyDictionary<string, EnumModel> enums)
    {
        var node = new JObject()
            .Add("key", type.Key)
            .Add("name", type.Name)
            .Add("kind", type.Kind)
            .Add("localized", type.Localized)
            .Add("titleField", type.TitleField);
        node.Add("route", type.Kind == "page"
            ? new JObject()
                .Add("tokens", new JArray(type.RouteTokens.Select(t => (JNode)new JString(t))))
                .Add("tree", type.RouteTokens.Contains("parent"))
            : JNull.Instance);
        if (type.Kind == "component")
        {
            node.Add("standalone", type.Standalone);
        }
        if (type.Kind == "asset")
        {
            node.Add("assetKind", type.AssetKind);
        }
        if (type.Plural is not null)
        {
            node.Add("plural", type.Plural);
        }
        if (type.Visibility.Count > 0)
        {
            node.Add("visibility", new JArray(type.Visibility.Select(v => (JNode)new JString(v))));
        }
        // Members only a type that declares them has, so a model without them keeps its manifest.
        if (type.HasChildRule)
        {
            node.Add("childTypes", new JArray(type.ChildTypes.Select(k => (JNode)new JString(k))));
        }
        if (type.HasParentRule)
        {
            node.Add("parentTypes", new JArray(type.ParentTypes.Select(k => (JNode)new JString(k))));
        }
        if (type.Leaf)
        {
            node.Add("leaf", true);
        }
        if (type.AllowedSites.Count > 0)
        {
            node.Add("allowedSites", new JArray(type.AllowedSites.OrderBy(s => s, StringComparer.Ordinal).Select(s => (JNode)new JString(s))));
        }
        if (type.IsTerm)
        {
            node.Add("term", true);
        }
        if (type.Singleton)
        {
            node.Add("singleton", true);
            if (type.SingletonKey is not null)
            {
                node.Add("singletonKey", type.SingletonKey);
            }
        }
        if (type.Redirects)
        {
            node.Add("redirects", true);
        }
        if (type.RenamedFrom.Count > 0)
        {
            node.Add("renamedFrom", new JArray(type.RenamedFrom.Select(k => (JNode)new JString(k))));
        }
        if (type.Retired)
        {
            node.Add("retired", true);
        }
        // The editor attributes' default text ([Display]), only when declared, so a model without them keeps its manifest.
        if (type.Label is not null)
        {
            node.Add("label", type.Label);
        }
        if (type.Description is not null)
        {
            node.Add("description", type.Description);
        }
        if (type.WriteMode)
        {
            node.Add("writeMode", true);
        }
        if (type.StartingContent is not null)
        {
            node.Add("startingContent", type.StartingContent);
        }
        node.Add("fields", new JArray(type.Fields.Select(f => BuildField(f, objects, enums))));
        if (type.Computed.Count > 0)
        {
            node.Add("computed", new JArray(type.Computed.Select(f => BuildComputed(f, enums))));
        }
        return node;
    }

    /// <summary>A computed field: its key, value shape, rules and editor metadata (it has no default, constraints or localization).</summary>
    private static JNode BuildComputed(FieldModel field, IReadOnlyDictionary<string, EnumModel> enums)
    {
        var node = new JObject()
            .Add("key", field.Key)
            .Add("kind", field.Kind)
            .Add("format", field.Format)
            .Add("nullable", field.Nullable);
        AddValueShape(node, field, enums);
        if (field.Permission is { } permission)
        {
            node.Add("requiresPermission", permission);
        }
        if (field.PersonalData)
        {
            node.Add("personalData", true);
        }
        if (field.Visibility.Count > 0)
        {
            node.Add("visibility", new JArray(field.Visibility.Select(v => (JNode)new JString(v))));
        }
        AddEditor(node, field.Editor);
        return node;
    }

    /// <summary>The editor attributes' members, each only when declared, so a model without them keeps its manifest.</summary>
    private static void AddEditor(JObject node, EditorModel? editor)
    {
        if (editor is null)
        {
            return;
        }
        if (editor.Label is not null)
        {
            node.Add("label", editor.Label);
        }
        if (editor.Description is not null)
        {
            node.Add("description", editor.Description);
        }
        if (editor.Placeholder is not null)
        {
            node.Add("placeholder", editor.Placeholder);
        }
        if (editor.Group is not null)
        {
            node.Add("group", editor.Group);
        }
        if (editor.Order is { } order)
        {
            node.Add("order", JNumber.From(order));
        }
        if (editor.Hidden)
        {
            node.Add("hidden", true);
        }
        if (editor.ReadOnly)
        {
            node.Add("readOnly", true);
        }
        if (editor.MultiLine)
        {
            node.Add("multiLine", true);
        }
    }

    /// <summary>The members that describe an enum's or a list's values.</summary>
    private static void AddValueShape(JObject node, FieldModel field, IReadOnlyDictionary<string, EnumModel> enums)
    {
        if (field.Kind == "enum")
        {
            node.Add("enum", enums.TryGetValue(field.EnumName!, out var e) ? e.Name : null);
        }
        if (field.Kind == "list")
        {
            var item = new JObject().Add("kind", field.ItemKind).Add("format", field.ItemFormat);
            if (field.ItemKind == "enum")
            {
                item.Add("enum", enums.TryGetValue(field.EnumName!, out var e) ? e.Name : null);
            }
            node.Add("item", item);
        }
    }

    private static JNode BuildField(FieldModel field, IReadOnlyDictionary<string, ObjectModel> objects, IReadOnlyDictionary<string, EnumModel> enums)
    {
        var constraints = new JObject();
        if (field.MinLength is { } minLength)
        {
            constraints.Add("minLength", JNumber.From(minLength));
        }
        if (field.MaxLength is { } maxLength)
        {
            constraints.Add("maxLength", JNumber.From(maxLength));
        }
        if (field.Minimum is { } minimum)
        {
            constraints.Add("min", JNumber.From(minimum));
        }
        if (field.Maximum is { } maximum)
        {
            constraints.Add("max", JNumber.From(maximum));
        }
        if (field.MaxItems is { } maxItems)
        {
            constraints.Add("maxItems", JNumber.From(maxItems));
        }
        if (field.Pattern is { } pattern)
        {
            constraints.Add("pattern", pattern);
        }
        if (field.Unique)
        {
            constraints.Add("unique", true);
        }

        var node = new JObject()
            .Add("key", field.Key)
            .Add("kind", field.Kind)
            .Add("format", field.Format)
            .Add("required", field.Required)
            .Add("nullable", field.Nullable)
            .Add("localized", field.Localized);
        if (field.Matched)
        {
            node.Add("matched", true);
        }
        if (field.MatchedInvariant)
        {
            node.Add("matchedInvariant", true);
        }
        node
            .Add("default", DefaultJson(field.Default, objects))
            .Add("constraints", constraints)
            .Add("builtIn", field.BuiltIn);
        switch (field.Kind)
        {
            case "ref" or "refs" or "asset":
                node.Add("targets", new JArray(field.TargetKeys.Select(k => (JNode)new JString(k))));
                break;
            case "component" or "components":
                node.Add("components", new JArray(field.TargetKeys.Select(k => (JNode)new JString(k))));
                break;
            case "richText" when field.TargetKeys.Count > 0:
                node.Add("components", new JArray(field.TargetKeys.Select(k => (JNode)new JString(k))));
                break;
            case "object" or "objects":
                node.Add("object", objects.TryGetValue(field.ObjectName!, out var obj) ? obj.Name : null);
                break;
        }
        if (field.Interface is { } declared)
        {
            node.Add("interface", declared);
        }
        AddValueShape(node, field, enums);
        if (field.AllowDeclared)
        {
            node.Add("allow", new JObject()
                .Add("nodes", new JArray(field.AllowedNodes.Select(n => (JNode)new JString(n))))
                .Add("marks", new JArray(field.AllowedMarks.Select(m => (JNode)new JString(m)))));
        }
        if (field.Permission is { } permission)
        {
            node.Add("requiresPermission", permission);
        }
        if (field.RenamedFrom.Count > 0)
        {
            node.Add("renamedFrom", new JArray(field.RenamedFrom.Select(k => (JNode)new JString(k))));
        }
        if (field.Retired)
        {
            node.Add("retired", true);
        }
        if (field.Filterable)
        {
            node.Add("filterable", true);
        }
        if (field.Sortable)
        {
            node.Add("sortable", true);
        }
        if (field.Searchable is { } weight)
        {
            node.Add("searchable", weight);
        }
        if (field.PersonalData)
        {
            node.Add("personalData", true);
        }
        if (field.PersonalDataPlaceholder is { } placeholder)
        {
            node.Add("personalDataPlaceholder", placeholder);
        }
        if (field.NoStega)
        {
            node.Add("stega", false);
        }
        if (field.Visibility.Count > 0)
        {
            node.Add("visibility", new JArray(field.Visibility.Select(v => (JNode)new JString(v))));
        }
        AddEditor(node, field.Editor);
        return node;
    }

    private static JNode DefaultJson(FieldDefault value, IReadOnlyDictionary<string, ObjectModel> objects) => value.Kind switch
    {
        "string" => new JString(value.Text!),
        "number" => new JNumber(value.Text!),
        "decimal" or "enum" => new JString(value.Text!),
        "bool" => new JBool(value.Text == "true"),
        "richTextEmpty" => new JObject()
            .Add("type", "doc")
            .Add("attrs", new JObject().Add("schemaVersion", JNumber.From(1)))
            .Add("content", new JArray([])),
        "emptyList" => new JArray([]),
        "list" => new JArray(value.Items.Select(item => (JNode)DefaultJson(item, objects))),
        "object" when objects.TryGetValue(value.Text!, out var obj) => ObjectDefault(obj, objects),
        _ => JNull.Instance,
    };

    private static JObject ObjectDefault(ObjectModel obj, IReadOnlyDictionary<string, ObjectModel> objects)
    {
        var result = new JObject();
        foreach (var field in obj.Fields)
        {
            result.Add(field.Key, DefaultJson(field.Default, objects));
        }
        return result;
    }

    private static string Header(string? ns)
    {
        var sb = new StringBuilder();
        sb.Append("// <auto-generated/>\n#nullable enable\n\n");
        if (ns is not null)
        {
            sb.Append("namespace ").Append(ns).Append(";\n\n");
        }
        return sb.ToString();
    }

    private static string EmitManifest(ModelMarker marker, string manifest, string hash)
    {
        var sb = new StringBuilder(Header(marker.Namespace));
        sb.Append("partial class ").Append(CSharpNames.Identifier(marker.ClassName)).Append('\n');
        sb.Append("{\n");
        sb.Append("    /// <summary>The schema manifest hash.</summary>\n");
        sb.Append("    public const string ManifestHash = \"").Append(hash).Append("\";\n\n");
        sb.Append("    /// <summary>The schema manifest, exactly as the build writes it to aronia.schema.json.</summary>\n");
        sb.Append("    public const string ManifestJson = \"\"\"\"\n");
        sb.Append(manifest);
        sb.Append("\"\"\"\";\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private sealed record CollisionInfo(LocationInfo? Location, string OwnerName, string? PackageAssembly);

    /// <summary>Where a GraphQL name collision is reported (on what took the name second), and its type and package.</summary>
    private static CollisionInfo Collision(Aronia.GraphQL.Sdl.SdlError error, IReadOnlyList<TypeModel> types, IEnumerable<ObjectModel> objects, IEnumerable<EnumModel> enums)
    {
        switch (error.OwnerKind)
        {
            case "type":
            {
                var type = types.FirstOrDefault(t => t.Key == error.Owner);
                return new CollisionInfo(type?.Location, type?.Name ?? error.Owner, type?.PackageAssembly);
            }
            case "field":
            {
                var dot = error.Owner.LastIndexOf('.');
                var (owner, key) = dot < 0 ? (error.Owner, "") : (error.Owner.Substring(0, dot), error.Owner.Substring(dot + 1));
                var type = types.FirstOrDefault(t => t.Key == owner);
                if (type is not null)
                {
                    var field = type.Fields.FirstOrDefault(f => f.Key == key);
                    return new CollisionInfo(field?.Location ?? type.Location, type.Name, type.PackageAssembly);
                }
                var obj = objects.FirstOrDefault(o => o.Name == owner);
                if (obj is not null)
                {
                    var field = obj.Fields.FirstOrDefault(f => f.Key == key);
                    return new CollisionInfo(field?.Location ?? obj.Location, obj.Name, obj.PackageAssembly);
                }
                return new CollisionInfo(null, owner, null);
            }
            case "object":
            {
                var obj = objects.FirstOrDefault(o => o.Name == error.Owner);
                return new CollisionInfo(obj?.Location, obj?.Name ?? error.Owner, obj?.PackageAssembly);
            }
            case "enum":
            {
                var e = enums.FirstOrDefault(e => e.Name == error.Owner);
                return new CollisionInfo(e?.Location, e?.Name ?? error.Owner, e?.PackageAssembly);
            }
            case "member":
            {
                var dot = error.Owner.LastIndexOf('.');
                var e = dot < 0 ? null : enums.FirstOrDefault(e => e.Name == error.Owner.Substring(0, dot));
                var member = dot < 0 ? null : e?.Members.FirstOrDefault(m => m.Key == error.Owner.Substring(dot + 1));
                return new CollisionInfo(member?.Location ?? e?.Location, e?.Name ?? error.Owner, e?.PackageAssembly);
            }
            case "interface":
            {
                var owner = types.FirstOrDefault(t => t.Fields.Any(f => f.Interface is { } i && (i == error.Owner || i.EndsWith("." + error.Owner, StringComparison.Ordinal))));
                return owner is null
                    ? new CollisionInfo(null, error.Owner, null)
                    : new CollisionInfo(owner.Fields.FirstOrDefault(f => f.Interface is { } i && (i == error.Owner || i.EndsWith("." + error.Owner, StringComparison.Ordinal)))?.Location ?? owner.Location, owner.Name, owner.PackageAssembly);
            }
            default:
                return new CollisionInfo(null, error.Owner, null);
        }
    }

    private static string EmitGraphQL(ModelMarker marker, string sdl)
    {
        var sb = new StringBuilder(Header(marker.Namespace));
        sb.Append("/// <summary>The model's GraphQL schema, exactly as the build writes it to aronia.graphql.</summary>\n");
        sb.Append("internal static class AroniaGraphQLSchema\n{\n");
        sb.Append("    public const string Sdl = \"\"\"\"\"\n");
        sb.Append(sdl);
        sb.Append("\"\"\"\"\";\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>
    /// The getters of a type's partial computed properties: what the type's own method computes, or nothing where the reader the instance was
    /// read for isn't admitted to the value (docs/spec/04-schema.md#computed-values-rules).
    /// </summary>
    private static string EmitGuarded(TypeModel type)
    {
        const string Serialization = "global::Aronia.Serialization.";
        var fullName = type.FullName.Replace("global::", "");
        var dot = fullName.LastIndexOf('.');
        var sb = new StringBuilder(Header(dot < 0 ? null : fullName.Substring(0, dot)));
        sb.Append("partial ").Append(type.IsRecord ? "record" : "class").Append(' ').Append(CSharpNames.Identifier(type.Name)).Append(" : ").Append(Serialization).Append("IComputedAccess\n{\n");
        sb.Append("    private ").Append(Serialization).Append("ComputedAccess __computedAccess;\n\n");
        sb.Append("    void ").Append(Serialization).Append("IComputedAccess.Restrict(").Append(Serialization).Append("ComputedAccess access) => __computedAccess = access;\n");
        foreach (var field in type.Computed.Where(c => c.GuardedType is not null))
        {
            sb.Append("\n    public partial ").Append(field.GuardedType).Append(' ').Append(CSharpNames.Identifier(field.PropertyName)).Append(" =>\n        __computedAccess.Hides(").Append(Literal(field.Key)).Append(") ? ")
                // Typed: beside a method that gives an int, a bare default would be 0 for an int?.
                .Append(field.Kind == "list" ? "[]" : $"default({field.GuardedType})").Append(" : ").Append(ModelParser.ComputeMethod(field.PropertyName)).Append("();\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string EmitBrokenModel(ModelMarker marker)
    {
        var sb = new StringBuilder(Header(marker.Namespace));
        sb.Append("partial class ").Append(CSharpNames.Identifier(marker.ClassName)).Append('\n');
        sb.Append("{\n");
        sb.Append("    public static global::Aronia.ContentModel Model =>\n");
        sb.Append("        throw new global::System.InvalidOperationException(\"The content model has errors; see the PD diagnostics.\");\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string EmitSite(SiteModel site)
    {
        var strategy = site.UrlStrategy switch
        {
            "localePrefix" => "LocalePrefix",
            "localePrefixExceptDefault" => "LocalePrefixExceptDefault",
            "hostPerLocale" => "HostPerLocale",
            _ => "SingleLocale",
        };
        var sb = new StringBuilder(Header(site.Namespace));
        sb.Append("partial class ").Append(CSharpNames.Identifier(site.ClassName)).Append('\n');
        sb.Append("{\n");
        sb.Append("    /// <summary>The site declared by this class.</summary>\n");
        sb.Append("    public static global::Aronia.SiteDefinition Definition { get; } = new(\n");
        sb.Append("        ").Append(Literal(site.Id)).Append(",\n");
        sb.Append("        [").Append(string.Join(", ", site.Locales.Select(Literal))).Append("],\n");
        sb.Append("        global::Aronia.UrlStrategy.").Append(strategy).Append(",\n");
        sb.Append("        new global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.IReadOnlyList<string>>\n");
        sb.Append("        {\n");
        foreach (var fallback in site.Fallbacks)
        {
            sb.Append("            [").Append(Literal(fallback.Locale)).Append("] = [").Append(string.Join(", ", fallback.Chain.Select(Literal))).Append("],\n");
        }
        sb.Append("        })");
        if (site.FallbackRouting != "none" || site.FieldFallback)
        {
            sb.Append("\n    {\n");
            sb.Append("        FallbackRouting = global::Aronia.FallbackRouting.").Append(site.FallbackRouting == "redirect" ? "Redirect" : site.FallbackRouting == "canonical" ? "Canonical" : "None").Append(",\n");
            sb.Append("        FieldFallback = ").Append(site.FieldFallback ? "true" : "false").Append(",\n");
            sb.Append("    }");
        }
        sb.Append(";\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string EmitModel(ModelMarker marker, IReadOnlyList<TypeModel> types, IReadOnlyList<SiteModel> sites, IReadOnlyList<ObjectModel> objects,
        IReadOnlyList<EnumModel> enums)
    {
        var names = UniqueNames(types.Select(t => t.FullName).Concat(objects.Select(o => o.FullName)).Concat(enums.Select(e => e.FullName)),
            ShortName);
        var emitter = new SerializerEmitter(types, names, enums);
        var sb = new StringBuilder(Header(marker.Namespace));
        sb.Append("partial class ").Append(CSharpNames.Identifier(marker.ClassName)).Append('\n');
        sb.Append("{\n");
        sb.Append("    private static global::Aronia.ContentModel? _model;\n\n");
        sb.Append("    /// <summary>The content model generated from this assembly.</summary>\n");
        sb.Append("    public static global::Aronia.ContentModel Model => _model ??= new global::Aronia.ContentModel(\n");
        sb.Append("        ManifestJson,\n");
        sb.Append("        ManifestHash,\n");
        sb.Append("        [").Append(string.Join(", ", types.Select(t => names[t.FullName] + "Info"))).Append("],\n");
        var packageObjects = objects.Where(o => o.PackageAssembly is not null).ToList();
        if (packageObjects.Count == 0)
        {
            sb.Append("        [").Append(string.Join(", ", sites.Select(s => "global::" + (s.Namespace is null ? "" : s.Namespace + ".") + CSharpNames.Identifier(s.ClassName) + ".Definition"))).Append("]);\n");
        }
        else
        {
            sb.Append("        [").Append(string.Join(", ", sites.Select(s => "global::" + (s.Namespace is null ? "" : s.Namespace + ".") + CSharpNames.Identifier(s.ClassName) + ".Definition"))).Append("],\n");
            sb.Append("        [").Append(string.Join(", ", packageObjects.Select(o => "new global::Aronia.ObjectTypeInfo<" + o.FullName + ">(" + names[o.FullName] + "ToFields)"))).Append("]);\n");
        }

        foreach (var type in types)
        {
            var name = names[type.FullName];
            sb.Append('\n');
            sb.Append("    /// <summary>The generated type info and serializers for ").Append(type.Name).Append(" (").Append(Literal(type.Key)).Append(").</summary>\n");
            sb.Append("    public static global::Aronia.ContentTypeInfo<").Append(type.FullName).Append("> ").Append(name).Append("Info { get; } =\n");
            sb.Append("        new(").Append(Literal(type.Key)).Append(", ").Append(name).Append("ToFields, ").Append(name).Append("FromFields")
                .Append(type.Computed.Count > 0 ? ", " + name + "Computed" : "").Append(");\n\n");
            emitter.EmitSerializers(sb, name, type.FullName, [.. type.Fields.Where(f => !f.BuiltIn)]);
            if (type.Computed.Count > 0)
            {
                sb.Append('\n');
                emitter.EmitComputed(sb, name, type.FullName, [.. type.Computed]);
            }
        }

        foreach (var e in enums)
        {
            sb.Append('\n');
            sb.Append("    // The enum ").Append(e.Name).Append(": members by key.\n");
            emitter.EmitEnum(sb, names[e.FullName], e);
        }

        foreach (var obj in objects)
        {
            sb.Append('\n');
            sb.Append("    // The plain object ").Append(obj.Name).Append(".\n");
            emitter.EmitSerializers(sb, names[obj.FullName], obj.FullName, [.. obj.Fields]);
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>Writes the ToFields/FromFields pair of a content type, component type or plain object.</summary>
    private sealed class SerializerEmitter(IReadOnlyList<TypeModel> types, Dictionary<string, string> names, IReadOnlyList<EnumModel> enums)
    {
        private readonly Dictionary<string, EnumModel> _enums = enums.ToDictionary(e => e.FullName, StringComparer.Ordinal);

        /// <summary>
        /// The computed properties of an entry type, evaluated from an instance. Each on its own, so that a failure says which getters threw
        /// (<c>ComputedFailure</c>).
        /// </summary>
        public void EmitComputed(StringBuilder sb, string name, string fullName, IReadOnlyList<FieldModel> computed)
        {
            const string Failure = "global::Aronia.Serialization.ComputedFailure";
            sb.Append("    private static global::System.Text.Json.Nodes.JsonObject ").Append(name).Append("Computed(").Append(fullName).Append(" value)\n");
            sb.Append("    {\n");
            sb.Append("        var computed = new global::System.Text.Json.Nodes.JsonObject();\n");
            sb.Append("        global::System.Exception? failure = null;\n");
            foreach (var field in computed)
            {
                sb.Append("        try\n        {\n");
                sb.Append("            computed[").Append(Literal(field.Key)).Append("] = ").Append(WriteExpression(field, "value." + CSharpNames.Identifier(field.PropertyName))).Append(";\n");
                sb.Append("        }\n        catch (global::System.Exception exception)\n        {\n");
                sb.Append("            failure = ").Append(Failure).Append(".Add(failure, exception, ").Append(Literal(field.Key)).Append(");\n");
                sb.Append("        }\n");
            }
            sb.Append("        if (failure is not null)\n        {\n");
            sb.Append("            ").Append(Failure).Append(".Throw(failure);\n");
            sb.Append("        }\n");
            sb.Append("        return computed;\n");
            sb.Append("    }\n");
        }

        /// <summary>An enum's conversions to and from its member keys, without reflection.</summary>
        public void EmitEnum(StringBuilder sb, string name, EnumModel e)
        {
            var full = e.FullName;
            sb.Append("    private static string ").Append(name).Append("ToKey(").Append(full).Append(" value) => value switch\n    {\n");
            foreach (var member in e.Members)
            {
                sb.Append("        ").Append(full).Append('.').Append(CSharpNames.Identifier(member.Name)).Append(" => ").Append(Literal(member.Key)).Append(",\n");
            }
            sb.Append("        _ => throw new global::System.ArgumentOutOfRangeException(nameof(value), value, \"Not a member of ").Append(e.Name).Append(".\"),\n    };\n\n");
            sb.Append("    private static ").Append(full).Append(' ').Append(name).Append("FromKey(string key) => key switch\n    {\n");
            foreach (var member in e.Members)
            {
                sb.Append("        ").Append(Literal(member.Key)).Append(" => ").Append(full).Append('.').Append(CSharpNames.Identifier(member.Name)).Append(",\n");
            }
            sb.Append("        _ => throw new global::System.Text.Json.JsonException(\"'\" + key + \"' isn't a member of ").Append(e.Name).Append(".\"),\n    };\n");
        }

        private const string Json = "global::Aronia.Serialization.FieldJson";
        private const string Pair = "global::System.Collections.Generic.KeyValuePair<string, global::System.Text.Json.Nodes.JsonObject>";

        private readonly Dictionary<string, TypeModel> _byKey = types.ToDictionary(t => t.Key, StringComparer.Ordinal);

        public void EmitSerializers(StringBuilder sb, string name, string fullName, IReadOnlyList<FieldModel> fields)
        {
            if (fields.Any(f => f.Visibility.Count > 0))
            {
                // A field with a visibility (M20-B) is left out when it is empty: a reader it doesn't admit read it as
                // empty, and what that reader writes back must not clear it (clearing it is an explicit unset).
                sb.Append("    private static global::System.Text.Json.Nodes.JsonObject ").Append(name).Append("ToFields(").Append(fullName).Append(" value)\n");
                sb.Append("    {\n");
                // Not var, which would be the type of a model that names one @var.
                sb.Append("        global::System.Text.Json.Nodes.JsonObject fields = new();\n");
                foreach (var field in fields)
                {
                    if (field.Visibility.Count > 0)
                    {
                        var member = CSharpNames.Identifier(field.PropertyName);
                        var node = CSharpNames.Identifier(field.PropertyName + "Node");
                        sb.Append("        if (").Append(WriteExpression(field, "value." + member))
                            .Append(" is { } ").Append(node).Append(" && ").Append(node)
                            .Append(" is not global::System.Text.Json.Nodes.JsonArray { Count: 0 })\n");
                        sb.Append("        {\n");
                        sb.Append("            fields[").Append(Literal(field.Key)).Append("] = ").Append(node).Append(";\n");
                        sb.Append("        }\n");
                    }
                    else
                    {
                        sb.Append("        fields[").Append(Literal(field.Key)).Append("] = ").Append(WriteExpression(field, "value." + CSharpNames.Identifier(field.PropertyName))).Append(";\n");
                    }
                }
                sb.Append("        return fields;\n");
                sb.Append("    }\n\n");
            }
            else
            {
                sb.Append("    private static global::System.Text.Json.Nodes.JsonObject ").Append(name).Append("ToFields(").Append(fullName).Append(" value) => new()\n");
                sb.Append("    {\n");
                foreach (var field in fields)
                {
                    sb.Append("        [").Append(Literal(field.Key)).Append("] = ").Append(WriteExpression(field, "value." + CSharpNames.Identifier(field.PropertyName))).Append(",\n");
                }
                sb.Append("    };\n\n");
            }

            sb.Append("    private static ").Append(fullName).Append(' ').Append(name).Append("FromFields(global::System.Text.Json.Nodes.JsonObject fields) => new()\n");
            sb.Append("    {\n");
            foreach (var field in fields)
            {
                sb.Append("        ").Append(CSharpNames.Identifier(field.PropertyName)).Append(" = ").Append(ReadExpression(field)).Append(",\n");
            }
            sb.Append("    };\n");
        }

        private string WriteExpression(FieldModel field, string value) => field.Accessor switch
        {
            "string" => $"{Json}.FromString({value})",
            "int32" => $"{Json}.FromInt32({value})",
            "int64" => $"{Json}.FromInt64({value})",
            "double" => $"{Json}.FromDouble({value})",
            "bool" => $"{Json}.FromBoolean({value})",
            "date" => $"{Json}.FromDate({value})",
            "time" => $"{Json}.FromTime({value})",
            "instant" => $"{Json}.FromInstant({value})",
            "richText" => $"{Json}.FromRichText({value})",
            "decimal" => $"{Json}.FromDecimal({value})",
            "slug" => $"{Json}.FromSlug({value})",
            "geo" => $"{Json}.FromGeo({value})",
            "blob" => $"{Json}.FromBlob({value})",
            "json" => $"{Json}.FromJson({value})",
            "enum" => $"{Json}.FromEnum({value}, {names[field.EnumName!]}ToKey)",
            "list" => $"{Json}.FromList({value}, {ItemWriter(field)})",
            "link" => $"{Json}.FromLink({value})",
            "ref" => $"{Json}.FromRef({value})",
            "refs" => $"{Json}.FromRefs({value})",
            "asset" => $"{Json}.FromAsset({value})",
            "object" => $"{Json}.FromObject({value}, {names[field.ObjectName!]}ToFields)",
            "objects" => $"{Json}.FromObjects({value}, {names[field.ObjectName!]}ToFields)",
            "component" => $"{Json}.FromComponent({value}, {ComponentWriter(field)}, {SharedKey(field)})",
            "components" => $"{Json}.FromComponents({value}, {ComponentWriter(field)}, {SharedKey(field)})",
            _ => throw new InvalidOperationException(field.Accessor),
        };

        private string ReadExpression(FieldModel field)
        {
            var key = Literal(field.Key);
            string read;
            switch (field.Accessor)
            {
                case "list":
                    var listRead = $"{Json}.ToList<{field.ItemType}>(fields, {key}, {ItemReader(field)})";
                    return field.Default.Kind == "list" && field.Default.Items.Count > 0
                        ? $"fields.ContainsKey({key}) ? {listRead} : {ListDefaultCode(field)}"
                        : listRead;
                case "enum":
                    read = $"{Json}.ToEnum(fields, {key}, {names[field.EnumName!]}FromKey)";
                    break;
                case "richText" when field.TypeArgument is not null:
                    read = $"{Json}.ToRichText<{field.TypeArgument}>(fields, {key})";
                    break;
                case "refs":
                    return $"{Json}.ToRefs<{field.TypeArgument}>(fields, {key})";
                case "objects":
                    return $"{Json}.ToObjects<{field.ObjectName}>(fields, {key}, {names[field.ObjectName!]}FromFields)";
                case "components":
                    return $"{Json}.ToComponents<{field.TypeArgument}>(fields, {key}, {ComponentReader(field)}, {SharedType(field)})";
                case "ref":
                    read = $"{Json}.ToRef<{field.TypeArgument}>(fields, {key})";
                    break;
                case "asset":
                    read = $"{Json}.ToAsset<{field.TypeArgument}>(fields, {key})";
                    break;
                case "link":
                    read = $"{Json}.ToLink(fields, {key})";
                    break;
                case "object":
                    if (!field.ClrNullable && field.Required)
                    {
                        return $"{Json}.ToRequiredObject<{field.ObjectName}>(fields, {key}, {names[field.ObjectName!]}FromFields)";
                    }
                    read = $"{Json}.ToObject<{field.ObjectName}>(fields, {key}, {names[field.ObjectName!]}FromFields)";
                    break;
                case "component":
                    read = $"{Json}.ToComponent<{field.TypeArgument}>(fields, {key}, {ComponentReader(field)}, {SharedType(field)})";
                    break;
                default:
                    var method = field.Accessor switch
                    {
                        "string" => "ToString",
                        "int32" => "ToInt32",
                        "int64" => "ToInt64",
                        "double" => "ToDouble",
                        "bool" => "ToBoolean",
                        "date" => "ToDate",
                        "time" => "ToTime",
                        "instant" => "ToInstant",
                        "richText" => "ToRichText",
                        "decimal" => "ToDecimal",
                        "slug" => "ToSlug",
                        "geo" => "ToGeo",
                        "blob" => "ToBlob",
                        "json" => "ToJson",
                        _ => throw new InvalidOperationException(field.Accessor),
                    };
                    read = $"{Json}.{method}(fields, {key})";
                    break;
            }

            if (field.ClrNullable)
            {
                return read;
            }
            if (field.Required)
            {
                return field.Accessor switch
                {
                    "string" => $"{Json}.ToRequiredString(fields, {key})",
                    "richText" or "ref" or "asset" or "link" or "component" or "blob" => $"{Json}.RequiredReference({read}, {key})",
                    "decimal" or "slug" or "geo" or "json" or "enum" => $"{Json}.Required({read}, {key})",
                    _ => $"{Json}.Required({read}, {key})",
                };
            }
            return $"{read} ?? {DefaultCode(field)}";
        }

        private List<TypeModel> Allowed(FieldModel field) => [.. field.TargetKeys.Select(k => _byKey[k])];

        /// <summary>Writes one list item.</summary>
        private string ItemWriter(FieldModel field) => field.ItemAccessor switch
        {
            "enum" => $"static v => {Json}.FromEnum(v, {names[field.EnumName!]}ToKey)",
            "string" => $"static v => {Json}.FromString(v)",
            _ => $"static v => {WriteExpression(field with { Accessor = field.ItemAccessor! }, "v")}",
        };

        /// <summary>Reads one list item.</summary>
        private string ItemReader(FieldModel field) => field.ItemAccessor switch
        {
            "enum" => $"static n => {names[field.EnumName!]}FromKey({Json}.ItemString(n))",
            "string" => $"static n => {Json}.ItemString(n)",
            "int32" => $"static n => {Json}.ItemInt32(n)",
            "int64" => $"static n => {Json}.ItemInt64(n)",
            "double" => $"static n => {Json}.ItemDouble(n)",
            "bool" => $"static n => {Json}.ItemBoolean(n)",
            "decimal" => $"static n => {Json}.ItemDecimal(n)",
            "date" => $"static n => {Json}.ItemDate(n)",
            "time" => $"static n => {Json}.ItemTime(n)",
            "instant" => $"static n => {Json}.ItemInstant(n)",
            "slug" => $"static n => new global::Aronia.Slug({Json}.ItemString(n))",
            "geo" => $"static n => {Json}.ItemGeo(n)",
            _ => throw new InvalidOperationException(field.ItemAccessor),
        };

        private string ComponentWriter(FieldModel field)
        {
            var allowed = Allowed(field);
            if (allowed.Count == 1 && allowed[0].FullName == field.TypeArgument)
            {
                return $"static c => new {Pair}({Literal(allowed[0].Key)}, {names[allowed[0].FullName]}ToFields(c))";
            }
            // Most-derived types first, so a component type deriving from another allowed one gets a reachable arm.
            var ordered = allowed.Select((t, i) => (Type: t, Index: i))
                .OrderByDescending(x => allowed.Count(o => x.Type.Implements.Contains(o.FullName)))
                .ThenBy(x => x.Index)
                .Select(x => x.Type);
            var arms = ordered.Select(t => $"{t.FullName} v => new {Pair}({Literal(t.Key)}, {names[t.FullName]}ToFields(v))")
                .Concat([$"_ => throw new global::System.ArgumentException(\"The component type \" + c.GetType().Name + \" isn't allowed in '{field.Key}'.\")"]);
            return $"static c => c switch {{ {string.Join(", ", arms)} }}";
        }

        private string ComponentReader(FieldModel field)
        {
            var arms = Allowed(field).Select(t => $"{Literal(t.Key)} => {names[t.FullName]}FromFields(f)")
                .Concat([$"_ => throw new global::System.Text.Json.JsonException(\"The component type '\" + type + \"' isn't allowed in '{field.Key}'.\")"]);
            return $"static (type, f) => type switch {{ {string.Join(", ", arms)} }}";
        }

        private string SharedKey(FieldModel field)
        {
            var standalone = Allowed(field).Where(t => t.Standalone);
            return "static t => " + string.Concat(standalone.Select(c => $"t == typeof({c.FullName}) ? {Literal(c.Key)} : ")) +
                $"throw new global::System.ArgumentException(\"The component type \" + t.Name + \" can't be shared in '{field.Key}'.\")";
        }

        private string SharedType(FieldModel field)
        {
            var arms = Allowed(field).Where(t => t.Standalone).Select(t => $"{Literal(t.Key)} => typeof({t.FullName})")
                .Concat([$"_ => throw new global::System.Text.Json.JsonException(\"The component type '\" + type + \"' can't be shared in '{field.Key}'.\")"]);
            return $"static type => type switch {{ {string.Join(", ", arms)} }}";
        }

        private string DefaultCode(FieldModel field) => field.Default.Kind switch
        {
            "string" when field.Accessor == "slug" => $"new global::Aronia.Slug({Literal(field.Default.Text!)})",
            "string" => Literal(field.Default.Text!),
            "bool" => field.Default.Text!,
            "number" when field.Accessor == "int64" => field.Default.Text + "L",
            "number" when field.Accessor == "double" => field.Default.Text!.Contains('.') || field.Default.Text.Contains('E') ? field.Default.Text + "d" : field.Default.Text + ".0",
            "number" => field.Default.Text!,
            "richTextEmpty" => field.TypeArgument is { } t ? $"global::Aronia.RichText<{t}>.Empty" : "global::Aronia.RichText.Empty",
            "decimal" => field.Default.Text + "m",
            "enum" => $"{field.EnumName}.{CSharpNames.Identifier(_enums[field.EnumName!].Members.First(m => m.Key == field.Default.Text).Name)}",
            "emptyList" => "[]",
            "list" => ListDefaultCode(field),
            "object" => $"new {field.Default.Text}()",
            _ => throw new InvalidOperationException(field.Default.Kind),
        };

        private string ListDefaultCode(FieldModel field)
        {
            if (field.Default.Items.Count == 0)
            {
                return "[]";
            }
            var itemType = field.ItemType ?? "object";
            var items = field.Default.Items.Select(item => ItemDefaultCode(field, item));
            return "new " + itemType + "[] { " + string.Join(", ", items) + " }";
        }

        private string ItemDefaultCode(FieldModel field, FieldDefault item)
        {
            var accessor = field.ItemAccessor;
            return item.Kind switch
            {
                "string" when accessor == "slug" => $"new global::Aronia.Slug({Literal(item.Text!)})",
                "string" => Literal(item.Text!),
                "bool" => item.Text!,
                "number" when accessor == "int64" => item.Text + "L",
                "number" when accessor == "double" => item.Text!.Contains('.') || item.Text.Contains('E') ? item.Text + "d" : item.Text + ".0",
                "number" => item.Text!,
                "decimal" => item.Text + "m",
                "enum" => $"{field.EnumName}.{CSharpNames.Identifier(_enums[field.EnumName!].Members.First(m => m.Key == item.Text).Name)}",
                _ => throw new InvalidOperationException(item.Kind),
            };
        }
    }

    /// <summary>A type's C# name without its namespace or <c>@</c>: <c>global::Sample.Model.Article</c> and <c>global::Article</c> are both <c>Article</c>.</summary>
    private static string ShortName(string fullName) => CSharpNames.TypeName(fullName);

    private static Dictionary<string, string> UniqueNames(IEnumerable<string> fullNames, Func<string, string> shortName)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fullName in fullNames)
        {
            if (result.ContainsKey(fullName))
            {
                continue;
            }
            var baseName = shortName(fullName);
            var name = baseName;
            for (var i = 2; !used.Add(name); i++)
            {
                name = baseName + i.ToString(CultureInfo.InvariantCulture);
            }
            result[fullName] = name;
        }
        return result;
    }

    private static string Literal(string value)
    {
        var sb = new StringBuilder();
        JString.WriteString(sb, value);
        return sb.ToString();
    }
}
